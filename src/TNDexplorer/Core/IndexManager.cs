using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using TNDexplorer.Models;
using TNDexplorer.Native;
using TNDexplorer.Services;

namespace TNDexplorer.Core
{
    public enum IndexingState
    {
        NotStarted,
        Indexing,
        Ready,
        Error,
    }

    public class IndexingProgressEventArgs : EventArgs
    {
        public string Message { get; set; }
        public int TotalEntries { get; set; }
        public IndexingState State { get; set; }
    }

    public class IndexManager : IDisposable
    {
        private readonly FileIndex _index;
        private readonly SearchEngine _searchEngine;
        private readonly NetworkDriveDetector _driveDetector;
        private readonly SettingsService _settingsService;
        private readonly NetworkIndexCache _networkCache;

        private readonly List<MftReader> _mftReaders = new List<MftReader>();
        private readonly List<UsnJournalMonitor> _usnMonitors = new List<UsnJournalMonitor>();
        private CancellationTokenSource _cts;
        private int _nextDriveIndex;
        private int _overLimitTargets;
        private volatile bool _targetsRegistered;
        private bool _disposed;

        private class NetTarget
        {
            public byte DriveIndex;
            public string Label;
            public string ScanRoot;
            public string CacheKey;
        }

        // ネットワークドライブと追加したフォルダ。走査する場所と保存名は登録時に 1 回だけ決め、更新・保存はここから引く
        private readonly ConcurrentDictionary<byte, NetTarget> _netTargets = new ConcurrentDictionary<byte, NetTarget>();

        // Track custom folder assignments for rescan
        private readonly Dictionary<string, byte> _customFolderIndexMap = new Dictionary<string, byte>(StringComparer.OrdinalIgnoreCase);
        // 変更監視用: ドライブごとの watchRoot（相対パス算出の起点）。
        // ネットワークドライブは "K:\\"、カスタムフォルダは実体パス(UNC等)。
        private readonly Dictionary<byte, string> _watchRootByDrive = new Dictionary<byte, string>();
        // 変更監視用: ドライブごとの擬似FRN採番カウンタ（遅延シード）。
        private readonly Dictionary<byte, ulong> _networkFrnCounter = new Dictionary<byte, ulong>();
        private readonly object _frnCounterLock = new object();
        // フルスキャン実行中のドライブ集合。実行中はそのドライブのリコンサイルをスキップして
        // スナップショット不整合による一時的な重複/孤児エントリを防ぐ。
        private readonly HashSet<byte> _rescanInProgress = new HashSet<byte>();
        private readonly object _rescanGuardLock = new object();
        // 初回走査が接続の失敗で一部だけ読めた対象（driveIndex）。リスキャンが成功して保存できるまで保存データを書かない。
        // キャッシュキーでなく driveIndex で持つのは、初回とリスキャン・終了時保存でキーの元のパスが違いうるため。
        private readonly HashSet<byte> _unsavedPartial = new HashSet<byte>();
        private NetworkChangeMonitor _changeMonitor;
        private AppSettings _currentSettings;
        private Timer _rescanTimer;
        private DateTime? _nextDailyRescanTime;
        // 「すべて更新」の実行中の印 (0/1)。Interlocked で扱う
        private int _rescanAllRunning;

        // Content search (grep-style): TextExtractor for on-demand file reading
        private TextExtractor _textExtractor;

        public FileIndex Index => _index;
        public SearchEngine SearchEngine => _searchEngine;
        public TextExtractor TextExtractor => _textExtractor;
        public IndexingState State { get; private set; } = IndexingState.NotStarted;
        public bool TargetsRegistered => _targetsRegistered;
        public event EventHandler<IndexingProgressEventArgs> ProgressChanged;

        public IndexManager(SettingsService settingsService)
        {
            _index = new FileIndex();
            _searchEngine = new SearchEngine(_index);
            _driveDetector = new NetworkDriveDetector();
            _settingsService = settingsService;
            _networkCache = new NetworkIndexCache();
        }

        public async Task InitializeAsync(AppSettings settings)
        {
            _cts = new CancellationTokenSource();
            _currentSettings = settings;
            State = IndexingState.Indexing;

            try
            {
                // Build drive letter ↔ UNC path mapping cache from non-elevated user session.
                // This must run before indexing so that folder path resolution works correctly.
                _driveDetector.BuildDriveLetterCache();

                // Set exclude patterns for search-time filtering
                // (applies to all index types: MFT, network, custom folders)
                _index.SetExcludePatterns(settings.ExcludePatterns);

                // Index local NTFS drives
                var localTasks = new List<Task>();
                foreach (var drive in settings.LocalDrives.Where(d => d.Enabled))
                {
                    if (!TryAllocateDriveIndex(out byte driveIndex))
                    {
                        AppLog.Warn("IndexManager", $"{drive.DriveLetter}: 対象の上限 (256 件) を超えたため登録しません");
                        continue;
                    }
                    _index.SetDriveLetter(driveIndex, drive.DriveLetter);

                    localTasks.Add(Task.Run(() => IndexLocalDrive(drive.DriveLetter, driveIndex, _cts.Token)));
                }

                int failedTargets = 0;

                // つながらない対象も登録する。つながるかどうかは走査の失敗の区別が受け持つ
                RegisterNetworkTargets(settings);

                var networkTasks = new List<Task>();
                foreach (var target in _netTargets.Values)
                {
                    networkTasks.Add(Task.Run(() =>
                        NetworkDriveDetector.RunImpersonated(() =>
                        {
                            if (!IndexTargetWithCache(
                                target.ScanRoot, target.Label, target.CacheKey, target.DriveIndex,
                                settings.ExcludePatterns, _cts.Token))
                                Interlocked.Increment(ref failedTargets);
                        })));
                }

                await Task.WhenAll(localTasks.Concat(networkTasks)).ConfigureAwait(false);

                State = IndexingState.Ready;
                int failedCount = Volatile.Read(ref failedTargets);
                var notes = new List<string>();
                if (failedCount > 0) notes.Add($"{failedCount} 件の対象を更新できませんでした");
                if (_overLimitTargets > 0) notes.Add($"{_overLimitTargets} 件の対象は上限のため登録できませんでした");
                RaiseProgress(
                    notes.Count > 0 ? $"インデックス構築完了（{string.Join("、", notes)}）" : "インデックス構築完了",
                    _index.TotalCount, IndexingState.Ready);

                // Start drive change monitoring
                _ = _driveDetector.MonitorDriveChanges(OnDriveChanged,
                    TimeSpan.FromSeconds(30), _cts.Token);

                // Start rescan scheduler (Daily / Interval / Manual)
                StartRescanScheduler(settings);

                // Start network change monitoring (opt-in)
                StartChangeMonitor(settings);

                // Initialize TextExtractor for content search (grep-style)
                InitializeTextExtractor(settings);
            }
            catch (Exception ex)
            {
                State = IndexingState.Error;
                RaiseProgress($"エラー: {ex.Message}", _index.TotalCount, IndexingState.Error);
            }
            finally
            {
                // 立たないと設定画面が開けず、誤った設定を直す手段が無くなる
                _targetsRegistered = true;
            }
        }

        /// <summary>
        /// 旧形式のネットワークドライブと追加したフォルダを、番号の割り当てと表への登録だけ行う。ファイルにもネットワークにも触らない。
        /// </summary>
        private void RegisterNetworkTargets(AppSettings settings)
        {
            try
            {
                foreach (var drive in settings.NetworkDrives.Where(d => d.Enabled))
                {
                    if (!TryAllocateDriveIndex(out byte driveIndex))
                    {
                        AppLog.Warn("IndexManager", $"{drive.DriveLetter}: 対象の上限 (256 件) を超えたため登録しません");
                        continue;
                    }
                    string rootPath = drive.DriveLetter + "\\";
                    _index.SetDriveLetter(driveIndex, drive.DriveLetter);
                    _watchRootByDrive[driveIndex] = rootPath;
                    _netTargets[driveIndex] = new NetTarget
                    {
                        DriveIndex = driveIndex,
                        Label = drive.DriveLetter,
                        ScanRoot = rootPath,
                        CacheKey = drive.DriveLetter,
                    };
                }

                if (settings.CustomFolders == null) return;
                foreach (var folder in settings.CustomFolders.Where(f => f.Enabled))
                {
                    if (string.IsNullOrWhiteSpace(folder.FolderPath)) continue;

                    // ドライブレター→UNCパス変換（管理者セッションではVBS非永続マッピングが見えないため）
                    string actualPath = ResolveCustomFolderPath(folder.FolderPath);
                    string scanRoot = WithTrailingSlash(actualPath);
                    var same = _netTargets.Values.FirstOrDefault(t => string.Equals(t.ScanRoot, scanRoot, StringComparison.OrdinalIgnoreCase));
                    if (same != null)
                    {
                        _customFolderIndexMap[folder.FolderPath] = same.DriveIndex;
                        AppLog.Info("IndexManager", $"{folder.FolderPath}: {same.Label} と同じ場所のため、同じ対象として扱います");
                        continue;
                    }

                    if (!TryAllocateDriveIndex(out byte driveIndex))
                    {
                        AppLog.Warn("IndexManager", $"{folder.FolderPath}: 対象の上限 (256 件) を超えたため登録しません");
                        continue;
                    }

                    _index.SetDriveLetter(driveIndex, actualPath);
                    _customFolderIndexMap[folder.FolderPath] = driveIndex;
                    _watchRootByDrive[driveIndex] = actualPath;
                    _netTargets[driveIndex] = new NetTarget
                    {
                        DriveIndex = driveIndex,
                        Label = folder.FolderPath,
                        ScanRoot = scanRoot,
                        CacheKey = GetCustomFolderCacheKey(actualPath),
                    };
                }
            }
            finally
            {
                _targetsRegistered = true;
            }
        }

        /// <summary>
        /// 番号は 1 バイト。使い切ったら false を返し、登録できなかった件数を数える（何もしないと 0 に戻って別の対象と混ざる）。
        /// </summary>
        private bool TryAllocateDriveIndex(out byte driveIndex)
        {
            if (_nextDriveIndex > byte.MaxValue)
            {
                driveIndex = 0;
                _overLimitTargets++;
                return false;
            }
            driveIndex = (byte)_nextDriveIndex++;
            return true;
        }

        /// <summary>
        /// 設定が有効な場合のみ、有効な全ネットワーク対象（ドライブ＋カスタムフォルダ）の変更監視を開始する。
        /// </summary>
        private void StartChangeMonitor(AppSettings settings)
        {
            if (!settings.NetworkChangeMonitorEnabled) return;

            var targets = new List<NetworkChangeTarget>();
            foreach (var kvp in _watchRootByDrive)
                targets.Add(new NetworkChangeTarget { DriveIndex = kvp.Key, WatchRootPath = kvp.Value });

            if (targets.Count == 0) return;

            _changeMonitor = new NetworkChangeMonitor(
                targets,
                ReconcileDirectories,
                RequestFullRescanForDrive,
                NetworkDriveDetector.RunImpersonated);
            _changeMonitor.Start();
        }

        /// <summary>
        /// 変更があったフォルダ群を、そのドライブのインデックスへ差分反映する（インピーソネーション下）。
        /// </summary>
        private void ReconcileDirectories(byte driveIndex, IReadOnlyCollection<string> dirFullPaths)
        {
            if (_cts == null || _cts.IsCancellationRequested) return;
            if (!_watchRootByDrive.TryGetValue(driveIndex, out string watchRoot)) return;
            lock (_rescanGuardLock) { if (_rescanInProgress.Contains(driveIndex)) return; }

            var excludePatterns = _currentSettings?.ExcludePatterns;
            var scanner = new NetworkDriveScanner();

            NetworkDriveDetector.RunImpersonated(() =>
            {
                var reconciler = new NetworkIndexReconciler(
                    _index,
                    driveIndex,
                    watchRoot,
                    path => scanner.ListDirectoryChildren(path, excludePatterns),
                    () => AllocateNetworkFrn(driveIndex));
                reconciler.ReconcileBatch(dirFullPaths);
            });

            RaiseProgress(null, _index.TotalCount, IndexingState.Ready);
        }

        /// <summary>
        /// 監視の取りこぼし時に、対象ドライブ（ネットワークドライブ or カスタムフォルダ）をフルスキャンで回収する。
        /// </summary>
        private void RequestFullRescanForDrive(byte driveIndex)
        {
            if (_cts == null || _cts.IsCancellationRequested) return;
            if (_currentSettings == null) return;
            if (!_netTargets.TryGetValue(driveIndex, out NetTarget target)) return;

            Task.Run(() => NetworkDriveDetector.RunImpersonated(() =>
                RescanTarget(target.ScanRoot, target.Label, target.CacheKey, target.DriveIndex,
                    _currentSettings.ExcludePatterns, _cts.Token)));
        }

        private void StartRescanScheduler(AppSettings settings)
        {
            // 設定の行ではなく登録できた対象で決める (全部が上限で登録されなかったときに空回りしない)
            if (_netTargets.IsEmpty) return;

            switch (settings.RescanMode)
            {
                case RescanMode.Daily:
                    StartDailyScheduler(settings);
                    break;
                case RescanMode.Interval:
                    // Enforce minimum 180 minutes to protect file servers from excessive load
                    int intervalMinutes = Math.Max(settings.NetworkRescanIntervalMinutes, 180);
                    if (intervalMinutes > 0)
                    {
                        int intervalMs = intervalMinutes * 60 * 1000;
                        _rescanTimer = new Timer(OnRescanTimerTick, null, intervalMs, intervalMs);
                    }
                    break;
                case RescanMode.Manual:
                    // No automatic rescan
                    break;
            }
        }

        private void StartDailyScheduler(AppSettings settings)
        {
            // Check if we missed today's scheduled rescan
            CheckMissedDailyRescan(settings);

            // Calculate next execution time
            _nextDailyRescanTime = CalculateNextDailyRescan(settings.DailyRescanHour, settings.DailyRescanMinute);

            // Check every minute (precision is sufficient, CPU cost negligible)
            _rescanTimer = new Timer(OnDailyTimerTick, null,
                TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(1));
        }

        private void CheckMissedDailyRescan(AppSettings settings)
        {
            // First run (no previous rescan ever recorded): skip.
            // The user just did a fresh index — triggering an immediate rescan would be wasteful
            // and could race with the initial scan's cache save operations.
            if (string.IsNullOrEmpty(settings.LastRescanTimestamp)) return;

            if (DateTime.TryParse(settings.LastRescanTimestamp, null,
                System.Globalization.DateTimeStyles.RoundtripKind, out DateTime lastRescan))
            {
                var todayScheduled = DateTime.Today
                    .AddHours(settings.DailyRescanHour)
                    .AddMinutes(settings.DailyRescanMinute);

                // Current time is past today's schedule, but last rescan was before it
                if (DateTime.Now > todayScheduled && lastRescan < todayScheduled)
                {
                    // Delay the missed rescan slightly to ensure all initial cache loads
                    // have completed (StartRescanScheduler is called after WhenAll, but
                    // giving an extra buffer avoids edge-case overlaps with SaveAllCaches).
                    Task.Run(async () =>
                    {
                        await Task.Delay(TimeSpan.FromSeconds(10)).ConfigureAwait(false);
                        ExecuteRescanAll();
                    });
                }
            }
        }

        private static DateTime CalculateNextDailyRescan(int hour, int minute)
        {
            var today = DateTime.Today.AddHours(hour).AddMinutes(minute);
            return DateTime.Now < today ? today : today.AddDays(1);
        }

        private void OnDailyTimerTick(object state)
        {
            if (_cts == null || _cts.IsCancellationRequested) return;
            if (!_nextDailyRescanTime.HasValue || _currentSettings == null) return;

            if (DateTime.Now >= _nextDailyRescanTime.Value)
            {
                // 1 日ずつ進めると、スリープ明けに過ぎた日数ぶん続けて走る
                _nextDailyRescanTime = CalculateNextDailyRescan(_currentSettings.DailyRescanHour, _currentSettings.DailyRescanMinute);
                Task.Run(() => ExecuteRescanAll());
            }
        }

        private void IndexLocalDrive(string driveLetter, byte driveIndex, CancellationToken ct)
        {
            RaiseProgress($"{driveLetter} をスキャン中...", _index.TotalCount, IndexingState.Indexing);

            var mftReader = new MftReader(driveLetter, driveIndex);
            lock (_mftReaders) { _mftReaders.Add(mftReader); }

            try
            {
                var progress = new Progress<MftScanProgress>(p =>
                {
                    RaiseProgress(
                        $"{p.DriveLetter} スキャン中... {p.EntriesFound:N0} 件",
                        _index.TotalCount,
                        IndexingState.Indexing);
                });

                var entries = mftReader.EnumerateAllEntries(ct, progress);
                _index.AddEntries(driveIndex, entries);

                RaiseProgress(
                    $"{driveLetter} 完了 ({entries.Count:N0} 件)",
                    _index.TotalCount,
                    IndexingState.Indexing);

                // Start USN Journal monitoring
                var journalData = mftReader.QueryOrCreateJournal();
                var monitor = new UsnJournalMonitor(
                    mftReader.VolumeHandle,
                    driveIndex,
                    _index,
                    journalData.UsnJournalID,
                    journalData.NextUsn);

                lock (_usnMonitors) { _usnMonitors.Add(monitor); }
                monitor.FileChanged += (s, e) =>
                {
                    RaiseProgress(null, _index.TotalCount, IndexingState.Ready);
                };

                // On journal overflow, re-read the full MFT for this drive
                string dl = driveLetter;
                byte di = driveIndex;
                monitor.JournalOverflow += (s, e) =>
                {
                    Debug.WriteLine($"Journal overflow on {dl}: triggering full MFT rescan");
                    Task.Run(() =>
                    {
                        try
                        {
                            var reader = new MftReader(dl, di);
                            var rescanEntries = reader.EnumerateAllEntries(_cts.Token);
                            _index.RemoveEntriesForDrive(di);
                            _index.AddEntries(di, rescanEntries);
                            RaiseProgress(
                                $"{dl} MFT再スキャン完了 ({rescanEntries.Count:N0} 件)",
                                _index.TotalCount, IndexingState.Ready);
                        }
                        catch (Exception ex)
                        {
                            Debug.WriteLine($"MFT rescan failed for {dl}: {ex.Message}");
                        }
                    });
                };

                monitor.Start();
            }
            catch (Exception ex)
            {
                RaiseProgress(
                    $"{driveLetter} エラー: {ex.Message}",
                    _index.TotalCount,
                    IndexingState.Indexing);
            }
        }

        /// <summary>
        /// Maximum cache age before it is considered too stale to use.
        /// Caches older than this will be discarded and a full rescan performed.
        /// </summary>
        private static readonly TimeSpan MaxCacheAge = TimeSpan.FromDays(7);

        /// <summary>
        /// 保存データがあれば読み込み、無ければ走査する。7 日を過ぎた保存データは消さずに読み込んでからリスキャンする。
        /// 走査やリスキャンに失敗したら false。
        /// </summary>
        private bool IndexTargetWithCache(string scanRoot, string label, string cacheKey,
            byte driveIndex, IReadOnlyList<string> excludePatterns, CancellationToken ct)
        {
            var cacheTimestamp = _networkCache.GetCacheTimestamp(cacheKey);
            bool stale = cacheTimestamp.HasValue && DateTime.Now - cacheTimestamp.Value > MaxCacheAge;

            // Try loading from cache
            var cached = _networkCache.Load(cacheKey);
            if (cached != null && cached.Count > 0)
            {
                RaiseProgress($"{label} キャッシュから読み込み中...", _index.TotalCount, IndexingState.Indexing);

                var entries = new List<FileEntry>();
                foreach (var c in cached)
                {
                    var flags = FileEntryFlags.Network;
                    if (c.IsDir) flags |= FileEntryFlags.Directory;

                    entries.Add(new FileEntry
                    {
                        FileReferenceNumber = c.FRN,
                        ParentFileReferenceNumber = c.ParentFRN,
                        Name = c.Name,
                        Size = c.Size,
                        ModifiedDate = c.Modified,
                        Flags = flags,
                        DriveIndex = driveIndex,
                    });
                }

                _index.AddEntries(driveIndex, entries);
                RaiseProgress(
                    $"{label} キャッシュ読込完了 ({entries.Count:N0} 件)",
                    _index.TotalCount,
                    IndexingState.Indexing);

                if (!stale) return true; // rescan is managed by the scheduler

                RaiseProgress($"{label} キャッシュが古いため再スキャンします...", _index.TotalCount, IndexingState.Indexing);
                return RescanTarget(scanRoot, label, cacheKey, driveIndex, excludePatterns, ct) == RescanResult.Updated;
            }

            // No cache: full scan
            return IndexTarget(scanRoot, label, cacheKey, driveIndex, excludePatterns, ct);
        }

        /// <summary>
        /// 初回走査。接続の失敗・キャンセルなら読めた分だけ索引に入れ、保存データは書かない（終了時の保存でも書かない）。
        /// </summary>
        private bool IndexTarget(string scanRoot, string label, string cacheKey,
            byte driveIndex, IReadOnlyList<string> excludePatterns, CancellationToken ct)
        {
            RaiseProgress($"{label} をスキャン中...", _index.TotalCount, IndexingState.Indexing);

            var scanner = new NetworkDriveScanner();

            try
            {
                var progress = new ImmediateProgress(p =>
                    RaiseProgress($"{label} スキャン中... {p.EntriesFound:N0} 件", _index.TotalCount, IndexingState.Indexing));

                var entries = scanner.ScanDrive(scanRoot, driveIndex, excludePatterns, ct, progress);
                _index.AddEntries(driveIndex, entries);

                if (scanner.Failed || ct.IsCancellationRequested)
                {
                    lock (_unsavedPartial) { _unsavedPartial.Add(driveIndex); }
                    AppLog.Warn("NetworkScan", $"{label}: 初回走査が{(scanner.Failed ? "接続の失敗" : "キャンセル")}で中断したため、保存データを書きません ({entries.Count} 件)");
                    if (scanner.Failed)
                    {
                        RaiseProgress(
                            entries.Count == 0
                                ? $"{label} に接続できませんでした。接続を確認してください"
                                : $"{label} は一部だけ読み取りました ({entries.Count:N0} 件)。接続を確認してください",
                            _index.TotalCount,
                            IndexingState.Indexing);
                    }
                    return false;
                }

                // Save to cache (with retry for transient IO errors)
                bool saved = SaveCacheWithRetry(cacheKey, entries);

                RaiseProgress(
                    $"{label} 完了 ({entries.Count:N0} 件){FormatScanErrorSuffix(label, scanner.ErrorCount)}{FormatSaveFailedSuffix(saved)}",
                    _index.TotalCount,
                    IndexingState.Indexing);
                return true;
            }
            catch (Exception ex)
            {
                AppLog.Error("NetworkScan", $"{label}: 走査に失敗しました", ex);
                RaiseProgress(
                    $"{label} エラー: {ex.Message}",
                    _index.TotalCount,
                    IndexingState.Indexing);
                return false;
            }
        }

        /// <summary>
        /// リスキャン。成功したときだけ索引を置き換えて保存する。キャンセル・接続の失敗では何も変えずに Failed、実行中の重複では Busy。
        /// </summary>
        private RescanResult RescanTarget(string scanRoot, string label, string cacheKey,
            byte driveIndex, IReadOnlyList<string> excludePatterns, CancellationToken ct)
        {
            lock (_rescanGuardLock)
            {
                if (!_rescanInProgress.Add(driveIndex))
                {
                    RaiseProgress($"{label} は更新中です", _index.TotalCount, IndexingState.Ready);
                    return RescanResult.Busy;
                }
            }

            // Add に成功したときだけ、この finally で印を外す
            try
            {
                var scanner = new NetworkDriveScanner();
                var progress = new ImmediateProgress(p =>
                    RaiseProgress($"{label} 更新中... {p.EntriesFound:N0} 件", _index.TotalCount, IndexingState.Indexing));
                var entries = scanner.ScanDrive(scanRoot, driveIndex, excludePatterns, ct, progress);

                if (ct.IsCancellationRequested) return RescanResult.Failed;

                if (scanner.Failed)
                {
                    AppLog.Warn("NetworkScan", $"{label}: リスキャンが接続の失敗で中断したため、前回の索引を使います");
                    RaiseProgress(
                        $"{label} を更新できませんでした。前回の索引を使います",
                        _index.TotalCount,
                        IndexingState.Ready);
                    return RescanResult.Failed;
                }

                // Replace index entries for this drive
                _index.RemoveEntriesForDrive(driveIndex);
                _index.AddEntries(driveIndex, entries);
                ResetNetworkFrnCounter(driveIndex);

                // Update cache (with retry for transient IO errors)
                bool saved = SaveCacheWithRetry(cacheKey, entries);
                if (saved)
                {
                    lock (_unsavedPartial) { _unsavedPartial.Remove(driveIndex); }
                }

                RaiseProgress(
                    $"{label} リスキャン完了 ({entries.Count:N0} 件){FormatSaveFailedSuffix(saved)}",
                    _index.TotalCount,
                    IndexingState.Ready);
                return RescanResult.Updated;
            }
            catch (Exception ex)
            {
                AppLog.Error("NetworkScan", $"{label}: リスキャンに失敗しました", ex);
                // 出さないと、左下が「更新中...」のまま残る
                RaiseProgress($"{label} を更新できませんでした", _index.TotalCount, IndexingState.Ready);
                return RescanResult.Failed;
            }
            finally
            {
                lock (_rescanGuardLock) { _rescanInProgress.Remove(driveIndex); }
            }
        }

        private enum RescanResult { Updated, Failed, Busy }

        // Progress<T> は通知を別のスレッドへ後回しにし、走査の最後の件数が完了の表示より後に届いて残る
        private sealed class ImmediateProgress : IProgress<NetworkScanProgress>
        {
            private readonly Action<NetworkScanProgress> _report;
            public ImmediateProgress(Action<NetworkScanProgress> report) { _report = report; }
            public void Report(NetworkScanProgress value) { _report(value); }
        }

        private static string WithTrailingSlash(string path)
        {
            return path.EndsWith("\\") ? path : path + "\\";
        }

        private static string FormatSaveFailedSuffix(bool saved)
        {
            return saved ? "" : "（索引を保存できませんでした）";
        }

        /// <summary>
        /// Resolve a custom folder path, converting drive letters to UNC paths if needed.
        /// Handles cases where VBS logon script mappings are invisible to the admin-elevated process.
        /// </summary>
        private static string ResolveCustomFolderPath(string folderPath)
        {
            if (string.IsNullOrEmpty(folderPath) || folderPath.Length < 2 || folderPath[1] != ':')
                return folderPath;

            string driveLetter = folderPath.Substring(0, 2);
            string uncBase = NetworkDriveDetector.GetUncPath(driveLetter);
            if (!string.IsNullOrEmpty(uncBase))
            {
                string remainder = folderPath.Length > 2 ? folderPath.Substring(2) : "";
                return (uncBase.TrimEnd('\\') + remainder).TrimEnd('\\');
            }
            return folderPath;
        }

        /// <summary>
        /// Generate a safe cache key for a custom folder path.
        /// Uses "CF_" prefix + sanitized path to avoid collision with network drive cache keys.
        /// </summary>
        private static string GetCustomFolderCacheKey(string folderPath)
        {
            // Sanitize path for use as filename: replace \ / : with _
            string safe = folderPath.Replace("\\", "_").Replace("/", "_").Replace(":", "_");
            return "CF_" + safe;
        }

        /// <summary>
        /// 指定ネットワークドライブ用に、既存FRNと衝突しない擬似FRNを採番する。
        /// 初回呼び出し時に現在の最大FRNからシードする。
        /// 不変条件: カウンタは単調増加。フルスキャンでエントリを 1..M に入れ替えた際は
        /// ResetNetworkFrnCounter で破棄し、次回採番時に新しい最大値から再シードする。
        /// </summary>
        private ulong AllocateNetworkFrn(byte driveIndex)
        {
            lock (_frnCounterLock)
            {
                if (!_networkFrnCounter.TryGetValue(driveIndex, out ulong current))
                {
                    ulong max = 0;
                    foreach (var e in _index.GetEntriesForDrive(driveIndex))
                        if (e.FileReferenceNumber > max) max = e.FileReferenceNumber;
                    current = max;
                }
                current++;
                _networkFrnCounter[driveIndex] = current;
                return current;
            }
        }

        /// <summary>
        /// フルスキャンでドライブのエントリを総入れ替えした後に呼ぶ。次回採番時に再シードさせる。
        /// </summary>
        private void ResetNetworkFrnCounter(byte driveIndex)
        {
            lock (_frnCounterLock)
            {
                _networkFrnCounter.Remove(driveIndex);
            }
        }

        private void OnRescanTimerTick(object state)
        {
            ExecuteRescanAll();
        }

        /// <summary>
        /// Execute a full rescan of all network drives and custom folders.
        /// Used by both the scheduler (Daily/Interval) and manual rescan.
        /// Updates LastRescanTimestamp and saves settings after completion.
        /// </summary>
        private void ExecuteRescanAll()
        {
            if (_cts == null || _cts.IsCancellationRequested) return;
            if (_currentSettings == null) return;

            if (Interlocked.CompareExchange(ref _rescanAllRunning, 1, 0) != 0)
            {
                RaiseProgress("リスキャンは実行中です", _index.TotalCount, IndexingState.Indexing);
                return;
            }

            try
            {
                RaiseProgress("リスキャン実行中...", _index.TotalCount, IndexingState.Indexing);

                var tasks = new List<Task<RescanResult>>();

                foreach (var target in _netTargets.Values)
                {
                    tasks.Add(Task.Run(() =>
                    {
                        RescanResult result = RescanResult.Failed;
                        NetworkDriveDetector.RunImpersonated(() =>
                            result = RescanTarget(
                                target.ScanRoot, target.Label, target.CacheKey, target.DriveIndex,
                                _currentSettings.ExcludePatterns, _cts.Token));
                        return result;
                    }));
                }

                if (tasks.Count == 0)
                {
                    RaiseProgress("リスキャンの対象がありません", _index.TotalCount, IndexingState.Ready);
                    return;
                }

                try
                {
                    Task.WaitAll(tasks.ToArray());
                }
                catch (AggregateException)
                {
                    // Individual rescan errors are already handled in RescanTarget
                }

                // ほかの経路で更新中の対象 (Busy) は失敗ではない
                int failed = tasks.Count(t => t.Status != TaskStatus.RanToCompletion || t.Result == RescanResult.Failed);
                if (failed == tasks.Count)
                {
                    RaiseProgress("リスキャンできませんでした。接続を確認してください", _index.TotalCount, IndexingState.Ready);
                    return;
                }

                // 一部が失敗しても記録する（記録しないと、起動のたびに正常な共有まで全部走査し直す）
                // Update timestamp and persist (read-modify-write to avoid overwriting dialog changes)
                _currentSettings.LastRescanTimestamp = DateTime.Now.ToString("o");
                try
                {
                    var fresh = _settingsService.Load();
                    fresh.LastRescanTimestamp = _currentSettings.LastRescanTimestamp;
                    _settingsService.Save(fresh);
                }
                catch (Exception ex) { Debug.WriteLine($"Settings save failed: {ex.Message}"); }

                RaiseProgress(
                    failed > 0 ? $"リスキャン完了（{failed} 件は更新できませんでした）" : "リスキャン完了",
                    _index.TotalCount, IndexingState.Ready);
            }
            finally
            {
                Interlocked.Exchange(ref _rescanAllRunning, 0);
            }
        }

        /// <summary>
        /// Trigger a manual rescan from the UI ("今すぐリスキャン" button).
        /// Runs asynchronously in the background.
        /// </summary>
        public void RequestManualRescan()
        {
            Task.Run(() => ExecuteRescanAll());
        }

        /// <summary>
        /// Trigger a rescan for a single custom folder.
        /// Runs asynchronously in the background.
        /// </summary>
        public void RequestRescanCustomFolder(string folderPath)
        {
            if (_cts == null || _cts.IsCancellationRequested) return;
            if (_currentSettings == null) return;
            if (string.IsNullOrWhiteSpace(folderPath)) return;
            if (!_customFolderIndexMap.TryGetValue(folderPath, out byte driveIndex)
                || !_netTargets.TryGetValue(driveIndex, out NetTarget target))
            {
                RaiseProgress($"{folderPath} は、設定を保存してアプリを起動し直すと更新できます", _index.TotalCount, State);
                return;
            }

            Task.Run(() =>
            {
                RaiseProgress($"{folderPath} を更新中...", _index.TotalCount, IndexingState.Indexing);
                bool ok = false;
                try
                {
                    NetworkDriveDetector.RunImpersonated(() =>
                        ok = RescanTarget(target.ScanRoot, target.Label, target.CacheKey, target.DriveIndex,
                            _currentSettings.ExcludePatterns, _cts.Token) == RescanResult.Updated);
                }
                catch (Exception ex)
                {
                    Debug.WriteLine($"Rescan failed for {folderPath}: {ex.Message}");
                    if (!ok) RaiseProgress($"{folderPath} を更新できませんでした", _index.TotalCount, IndexingState.Ready);
                }
                // 失敗のときは RescanTarget の表示（更新できませんでした等）を上書きしない
                if (ok) RaiseProgress("更新完了", _index.TotalCount, IndexingState.Ready);
            });
        }

        private void OnDriveChanged(DriveChangeEvent evt)
        {
            // Notify UI about drive changes
            string action = evt.ChangeType == DriveChangeType.Added ? "検出" : "切断";
            RaiseProgress(
                $"ドライブ {evt.DriveLetter} が{action}されました",
                _index.TotalCount,
                State);
        }

        /// <summary>
        /// Initialize TextExtractor for content search (grep-style, on-demand file reading).
        /// </summary>
        private void InitializeTextExtractor(AppSettings settings)
        {
            try
            {
                _textExtractor = new TextExtractor { MaxFileSizeBytes = MaxFileSizeBytesFor(settings) };

                if (!IFilterNativeMethods.IsIFilterAvailable())
                {
                    System.Diagnostics.Debug.WriteLine("IFilter (query.dll) is not available. Content search will use plain text extraction only.");
                }
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"Failed to initialize TextExtractor: {ex.Message}");
                _textExtractor = null;
            }
        }

        /// <summary>
        /// 設定の保存のあと、内容検索のサイズ上限を起動し直さずに入れ直す。
        /// </summary>
        public void ApplyTextExtractorSettings(AppSettings settings)
        {
            var extractor = _textExtractor;
            if (extractor != null) extractor.MaxFileSizeBytes = MaxFileSizeBytesFor(settings);
        }

        private static long MaxFileSizeBytesFor(AppSettings settings)
        {
            return settings.FullTextMaxFileSizeMB > 0 ? settings.FullTextMaxFileSizeMB * 1024 * 1024 : 0;
        }

        private static string FormatScanErrorSuffix(string target, int errorCount)
        {
            if (errorCount <= 0) return "";
            TNDexplorer.Services.AppLog.Warn("NetworkScan", $"{target}: アクセスできない項目 {errorCount}件");
            return $"（アクセスできない項目 {errorCount}件）";
        }

        private void RaiseProgress(string message, int totalEntries, IndexingState state)
        {
            ProgressChanged?.Invoke(this, new IndexingProgressEventArgs
            {
                Message = message,
                TotalEntries = totalEntries,
                State = state
            });
        }

        /// <summary>
        /// Save all network/custom folder caches to disk.
        /// Called on app exit to ensure cache persistence (Everythingと同様の仕組み).
        /// </summary>
        public void SaveAllCaches()
        {
            try
            {
                foreach (var target in _netTargets.Values)
                {
                    if (IsUnsavedPartial(target.DriveIndex)) continue;
                    var entries = _index.GetEntriesForDrive(target.DriveIndex);
                    if (entries.Count > 0)
                    {
                        SaveCacheWithRetry(target.CacheKey, entries);
                    }
                }
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"SaveAllCaches failed: {ex}");
            }
        }

        private bool IsUnsavedPartial(byte driveIndex)
        {
            lock (_unsavedPartial) { return _unsavedPartial.Contains(driveIndex); }
        }

        /// <summary>
        /// Save cache with retry for transient IO errors (network glitches, file locks).
        /// Retries up to 3 times with exponential backoff (200ms, 400ms, 800ms).
        /// 保存できたら true。失敗しても旧版の保存データは残る。
        /// </summary>
        private bool SaveCacheWithRetry(string cacheKey, List<FileEntry> entries)
        {
            const int maxRetries = 3;
            for (int attempt = 1; ; attempt++)
            {
                try
                {
                    _networkCache.Save(cacheKey, entries);
                    return true;
                }
                catch (IOException ex) when (attempt < maxRetries)
                {
                    Debug.WriteLine($"Cache save retry {attempt}/{maxRetries} for '{cacheKey}': {ex.Message}");
                    Thread.Sleep(200 * (1 << (attempt - 1))); // 200ms, 400ms
                }
                catch (Exception ex)
                {
                    AppLog.Error("NetworkIndexCache", $"Save failed for '{cacheKey}'", ex);
                    return false;
                }
            }
        }

        public void Dispose()
        {
            if (!_disposed)
            {
                _cts?.Cancel();
                // Disable timer callbacks before Dispose to prevent firing during cleanup
                _rescanTimer?.Change(Timeout.Infinite, Timeout.Infinite);
                _rescanTimer?.Dispose();
                _changeMonitor?.Dispose();

                // Save caches before disposing (Everythingのアプリ終了時保存と同様)
                SaveAllCaches();

                UsnJournalMonitor[] monitors;
                lock (_usnMonitors)
                {
                    monitors = _usnMonitors.ToArray();
                    _usnMonitors.Clear();
                }
                foreach (var monitor in monitors)
                    monitor.Dispose();

                MftReader[] readers;
                lock (_mftReaders)
                {
                    readers = _mftReaders.ToArray();
                    _mftReaders.Clear();
                }
                foreach (var reader in readers)
                    reader.Dispose();

                _cts?.Dispose();

                // Release the cached user impersonation token
                NetworkDriveDetector.ReleaseUserToken();

                _disposed = true;
            }
        }
    }
}
