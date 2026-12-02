using System;
using System.IO;
using System.Runtime.Serialization.Json;
using System.Text;
using System.Threading;
using TNDexplorer.Models;

namespace TNDexplorer.Services
{
    public class SettingsService
    {
        private readonly string _settingsPath;

        public SettingsService()
        {
            string appData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            string appFolder = Path.Combine(appData, "TNDexplorer");
            _settingsPath = Path.Combine(appFolder, "settings.json");
        }

        private const int LoadAttempts = 5;
        private const int LoadRetryDelayMs = 200;

        /// <summary>
        /// 一時的に読めないときは、ファイルに触らず LoadFailed の印を付けた既定値を返す（Save はそれを書かない）。
        /// </summary>
        public AppSettings Load()
        {
            byte[] json;
            for (int attempt = 1; ; attempt++)
            {
                try
                {
                    json = File.ReadAllBytes(_settingsPath);
                    break;
                }
                catch (FileNotFoundException) { return new AppSettings(); }
                catch (DirectoryNotFoundException) { return new AppSettings(); }
                catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
                {
                    if (attempt >= LoadAttempts)
                    {
                        AppLog.Error("SettingsService", "設定ファイルを読み込めませんでした", ex);
                        return new AppSettings { LoadFailed = true };
                    }
                    Thread.Sleep(LoadRetryDelayMs);
                }
            }

            try
            {
                using (var stream = new MemoryStream(json))
                {
                    var serializer = new DataContractJsonSerializer(typeof(AppSettings));
                    return (AppSettings)serializer.ReadObject(stream);
                }
            }
            catch
            {
                QuarantineCorruptFile();
                return new AppSettings();
            }
        }

        private void QuarantineCorruptFile()
        {
            try
            {
                string corruptPath = _settingsPath + ".corrupt";
                if (File.Exists(corruptPath))
                    File.Delete(corruptPath);
                File.Move(_settingsPath, corruptPath);
            }
            catch (Exception ex)
            {
                AppLog.Error("SettingsService", "設定ファイルの隔離に失敗しました", ex);
                System.Diagnostics.Debug.WriteLine($"Failed to quarantine corrupt settings: {ex.Message}");
            }
        }

        public void Save(AppSettings settings)
        {
            if (settings.LoadFailed)
            {
                AppLog.Warn("SettingsService", "設定を読み込めなかったため、保存しませんでした");
                return;
            }

            try
            {
                string dir = Path.GetDirectoryName(_settingsPath);
                if (!Directory.Exists(dir))
                    Directory.CreateDirectory(dir);

                byte[] payload;
                using (var stream = new MemoryStream())
                {
                    var serializer = new DataContractJsonSerializer(typeof(AppSettings));
                    using (var writer = JsonReaderWriterFactory.CreateJsonWriter(
                        stream, Encoding.UTF8, true, true, "  "))
                    {
                        serializer.WriteObject(writer, settings);
                        writer.Flush();
                    }
                    payload = stream.ToArray();
                }

                // 正規のファイルと同じフォルダに置く（File.Replace の条件）
                string tempPath = _settingsPath + "." + Guid.NewGuid().ToString("N").Substring(0, 8) + ".tmp";
                try
                {
                    using (var fs = new FileStream(tempPath, FileMode.Create, FileAccess.Write, FileShare.None))
                    {
                        fs.Write(payload, 0, payload.Length);
                        fs.Flush(true);
                    }

                    // 置き換えが済むまで正規の名前に旧版が残る。旧版が無い（FileNotFound）ときだけ移動する
                    try { File.Replace(tempPath, _settingsPath, null, true); }
                    catch (FileNotFoundException) { File.Move(tempPath, _settingsPath); }
                }
                finally
                {
                    try { if (File.Exists(tempPath)) File.Delete(tempPath); }
                    catch { }
                }
            }
            catch (Exception ex)
            {
                AppLog.Error("SettingsService", "設定の保存に失敗しました", ex);
                System.Diagnostics.Debug.WriteLine($"Failed to save settings: {ex.Message}");
            }
        }
    }
}
