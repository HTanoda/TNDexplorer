using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using TNDexplorer.Services;

namespace TNDexplorer.Core
{
    public class NetworkScanProgress
    {
        public int EntriesFound { get; set; }
        public string RootPath { get; set; }
    }

    public class NetworkDriveScanner
    {
        private const int MaxErrorLogEntries = 20;

        /// <summary>
        /// 直近の ScanDrive 呼び出しでアクセスできなかった項目の件数。
        /// </summary>
        public int ErrorCount { get; private set; }

        /// <summary>
        /// 直近の ScanDrive が「接続の失敗」で打ち切られたか。true のとき一覧は不完全で、索引の置き換えに使ってはならない。
        /// </summary>
        public bool Failed { get; private set; }

        /// <summary>
        /// 確認用の差し込み口。列挙の直前（引数はフォルダのパス）とルートの再確認の直前（"recheck:" + ルート）に呼ぶ。製品では常に null。
        /// </summary>
        internal static Func<string, Exception> FaultHook = null; // 確認用プログラムがリフレクションで代入する

        // 接続の失敗とみなす Win32 エラーコード（それ以外はその場所だけの失敗として続ける）
        private static readonly HashSet<int> ConnectionErrorCodes = new HashSet<int>
        {
            21, 51, 53, 54, 55, 57, 58, 59, 64, 67, 71, 121, 1167, 1203, 1222, 1225,
            1229, 1231, 1232, 1236, 1311, 1326, 2250,
        };

        public List<FileEntry> ScanDrive(
            string rootPath,
            byte driveIndex,
            IReadOnlyList<string> excludePatterns,
            CancellationToken ct,
            IProgress<NetworkScanProgress> progress = null)
        {
            var entries = new List<FileEntry>();
            ulong frnCounter = 0; // Generate pseudo-FRNs for network entries
            ErrorCount = 0;
            Failed = false;

            ScanDirectory(rootPath, driveIndex, excludePatterns, entries, ref frnCounter, 0, ct, progress);

            if (!Failed && !ct.IsCancellationRequested)
                RecheckRoot(rootPath);

            progress?.Report(new NetworkScanProgress
            {
                EntriesFound = entries.Count,
                RootPath = rootPath
            });

            return entries;
        }

        private void ScanDirectory(
            string path,
            byte driveIndex,
            IReadOnlyList<string> excludePatterns,
            List<FileEntry> entries,
            ref ulong frnCounter,
            ulong parentFrn,
            CancellationToken ct,
            IProgress<NetworkScanProgress> progress)
        {
            if (ct.IsCancellationRequested || Failed) return;

            try
            {
                var fault = FaultHook?.Invoke(path);
                if (fault != null) throw fault;

                foreach (var dir in Directory.EnumerateDirectories(path))
                {
                    if (ct.IsCancellationRequested) return;

                    string dirName = Path.GetFileName(dir);
                    if (ShouldExclude(dirName, excludePatterns)) continue;

                    frnCounter++;
                    ulong dirFrn = frnCounter;

                    var dirEntry = new FileEntry
                    {
                        FileReferenceNumber = dirFrn,
                        ParentFileReferenceNumber = parentFrn,
                        Name = dirName,
                        Flags = FileEntryFlags.Directory | FileEntryFlags.Network,
                        DriveIndex = driveIndex,
                    };

                    try
                    {
                        var dirInfo = new DirectoryInfo(dir);
                        dirEntry.ModifiedDate = dirInfo.LastWriteTime;
                    }
                    catch { }

                    entries.Add(dirEntry);

                    if (entries.Count % 10000 == 0)
                    {
                        progress?.Report(new NetworkScanProgress
                        {
                            EntriesFound = entries.Count,
                            RootPath = path
                        });
                    }

                    ScanDirectory(dir, driveIndex, excludePatterns, entries, ref frnCounter, dirFrn, ct, progress);
                    if (Failed) return;
                }

                foreach (var file in Directory.EnumerateFiles(path))
                {
                    if (ct.IsCancellationRequested) return;

                    string fileName = Path.GetFileName(file);

                    frnCounter++;

                    var fileEntry = new FileEntry
                    {
                        FileReferenceNumber = frnCounter,
                        ParentFileReferenceNumber = parentFrn,
                        Name = fileName,
                        Flags = FileEntryFlags.Network,
                        DriveIndex = driveIndex,
                    };

                    try
                    {
                        var fileInfo = new FileInfo(file);
                        fileEntry.Size = fileInfo.Length;
                        fileEntry.ModifiedDate = fileInfo.LastWriteTime;
                    }
                    catch { }

                    entries.Add(fileEntry);

                    if (entries.Count % 10000 == 0)
                    {
                        progress?.Report(new NetworkScanProgress
                        {
                            EntriesFound = entries.Count,
                            RootPath = path
                        });
                    }
                }
            }
            // ルート（parentFrn == 0）の失敗は種類を問わず接続の失敗
            catch (UnauthorizedAccessException ex) { RecordScanError(path, ex, parentFrn == 0); }
            catch (DirectoryNotFoundException ex) { RecordScanError(path, ex, parentFrn == 0); }
            catch (IOException ex) { RecordScanError(path, ex, parentFrn == 0); }
        }

        private void RecordScanError(string path, Exception ex, bool isRoot)
        {
            int code = GetWin32Code(ex);
            if (isRoot || ConnectionErrorCodes.Contains(code))
            {
                Failed = true;
                AppLog.Warn("NetworkScan", $"{path}: {ex.GetType().Name} (Win32={code}) 接続の失敗として走査を中止しました");
                return;
            }

            ErrorCount++;
            if (ErrorCount <= MaxErrorLogEntries)
                AppLog.Warn("NetworkScan", $"{path}: {ex.GetType().Name} (Win32={code})");
        }

        private void RecheckRoot(string rootPath)
        {
            try
            {
                var fault = FaultHook?.Invoke("recheck:" + rootPath);
                if (fault != null) throw fault;

                File.GetAttributes(rootPath);
            }
            catch (Exception ex)
            {
                Failed = true;
                AppLog.Warn("NetworkScan", $"{rootPath}: ルートの再確認に失敗しました {ex.GetType().Name} (Win32={GetWin32Code(ex)})");
            }
        }

        private static int GetWin32Code(Exception ex)
        {
            uint hr = unchecked((uint)ex.HResult);
            return (hr & 0xFFFF0000) == 0x80070000 ? (int)(hr & 0xFFFF) : 0;
        }

        private static bool ShouldExclude(string name, IReadOnlyList<string> patterns)
        {
            if (patterns == null) return false;
            for (int i = 0; i < patterns.Count; i++)
            {
                if (string.Equals(name, patterns[i], StringComparison.OrdinalIgnoreCase))
                    return true;
            }
            return false;
        }

        /// <summary>
        /// 指定フォルダの直下の子（ディレクトリ＋ファイル）だけを非再帰で列挙する。
        /// フォルダ自体が存在しない／アクセス不能の場合は null を返す（削除検出に使用）。
        /// 呼び出し側はインピーソネーション下で呼ぶこと。
        /// </summary>
        public List<FsChild> ListDirectoryChildren(string path, IReadOnlyList<string> excludePatterns)
        {
            if (!Directory.Exists(path))
                return null;

            var result = new List<FsChild>();
            try
            {
                foreach (var dir in Directory.EnumerateDirectories(path))
                {
                    string name = Path.GetFileName(dir);
                    if (ShouldExclude(name, excludePatterns)) continue;

                    DateTime modified = default(DateTime);
                    try { modified = new DirectoryInfo(dir).LastWriteTime; } catch { }

                    result.Add(new FsChild
                    {
                        Name = name,
                        IsDirectory = true,
                        Size = 0,
                        Modified = modified,
                    });
                }

                foreach (var file in Directory.EnumerateFiles(path))
                {
                    string name = Path.GetFileName(file);

                    long size = 0;
                    DateTime modified = default(DateTime);
                    try
                    {
                        var fi = new FileInfo(file);
                        size = fi.Length;
                        modified = fi.LastWriteTime;
                    }
                    catch { }

                    result.Add(new FsChild
                    {
                        Name = name,
                        IsDirectory = false,
                        Size = size,
                        Modified = modified,
                    });
                }
            }
            catch (UnauthorizedAccessException) { return null; }
            catch (DirectoryNotFoundException) { return null; }
            catch (IOException) { return null; }

            return result;
        }

        public async Task<List<FileEntry>> ScanDriveAsync(
            string rootPath,
            byte driveIndex,
            IReadOnlyList<string> excludePatterns,
            CancellationToken ct,
            IProgress<NetworkScanProgress> progress = null)
        {
            return await Task.Run(() => ScanDrive(rootPath, driveIndex, excludePatterns, ct, progress), ct)
                .ConfigureAwait(false);
        }
    }
}
