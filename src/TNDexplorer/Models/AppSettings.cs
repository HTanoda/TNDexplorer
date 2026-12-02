using System.Collections.Generic;
using System.Runtime.Serialization;

namespace TNDexplorer.Models
{
    [DataContract]
    public enum RescanMode
    {
        [EnumMember] Daily = 0,
        [EnumMember] Interval = 1,
        [EnumMember] Manual = 2,
    }

    [DataContract]
    public class AppSettings
    {
        /// <summary>
        /// Called before deserialization to set default values for newly added properties.
        /// DataContractSerializer ignores property initializers for fields not present in the data.
        /// </summary>
        [OnDeserializing]
        private void SetDefaults(StreamingContext context)
        {
            ContentSearchIncludeFilename = true;
            MaxSearchResults = 100000;
            NetworkRescanIntervalMinutes = 180;
            ExcludeHiddenFiles = true;
            ExcludeSystemFiles = true;
            IsFirstRun = true;
            WindowWidth = 900;
            WindowHeight = 600;
            WindowLeft = -1;
            WindowTop = -1;
            FullTextMaxFileSizeMB = 50;
            RescanMode = RescanMode.Daily;
            NetworkChangeMonitorEnabled = false;
            DailyRescanHour = 12;
            DailyRescanMinute = 30;
            Theme = "Light";
            SearchHistoryEnabled = true;
        }

        [OnDeserialized]
        private void OnDeserialized(StreamingContext context)
        {
            // Migration from old settings:
            // If LastRescanTimestamp is null, this is either a fresh install or
            // an upgrade from a version that didn't have RescanMode.
            // When the old NetworkRescanIntervalMinutes was 0, the user had disabled rescan.
            if (LastRescanTimestamp == null && NetworkRescanIntervalMinutes == 0)
            {
                RescanMode = RescanMode.Manual;
            }

            if (SearchHistory == null)
                SearchHistory = new List<string>();

            if (string.IsNullOrEmpty(Theme))
                Theme = "Light";
        }

        [DataMember]
        public List<DriveSettings> LocalDrives { get; set; } = new List<DriveSettings>();

        [DataMember]
        public List<NetworkDriveSettings> NetworkDrives { get; set; } = new List<NetworkDriveSettings>();

        [DataMember]
        public List<string> ExcludePatterns { get; set; } = new List<string>();

        [DataMember]
        public List<CustomFolderSettings> CustomFolders { get; set; } = new List<CustomFolderSettings>();

        // Display settings
        [DataMember]
        public bool AlternateRowColors { get; set; } = false;

        [DataMember]
        public bool GroupByFiscalYear { get; set; } = false;

        [DataMember]
        public int MaxSearchResults { get; set; } = 100000;

        [DataMember]
        public int NetworkRescanIntervalMinutes { get; set; } = 180;

        [DataMember]
        public RescanMode RescanMode { get; set; } = RescanMode.Daily;

        [DataMember]
        public int DailyRescanHour { get; set; } = 12;

        [DataMember]
        public int DailyRescanMinute { get; set; } = 30;

        [DataMember]
        public string LastRescanTimestamp { get; set; }

        /// <summary>
        /// ネットワークドライブ／カスタムフォルダの変更をFileSystemWatcherでリアルタイム監視するか。
        /// 既定false（オプトイン）。多人数環境ではファイルサーバーへの常時変更通知購読が発生するため注意。
        /// </summary>
        [DataMember]
        public bool NetworkChangeMonitorEnabled { get; set; } = false;

        [DataMember]
        public bool ExcludeHiddenFiles { get; set; } = true;

        [DataMember]
        public bool ExcludeSystemFiles { get; set; } = true;

        /// <summary>
        /// Whether advanced settings (Interval mode, hidden/system file scan) are enabled.
        /// When false, Interval mode and hidden/system file scan are locked.
        /// </summary>
        [DataMember]
        public bool AdvancedSettingsEnabled { get; set; } = false;

        [DataMember]
        public bool IsFirstRun { get; set; } = true;

        [DataMember]
        public double WindowWidth { get; set; } = 900;

        [DataMember]
        public double WindowHeight { get; set; } = 600;

        [DataMember]
        public double WindowLeft { get; set; } = -1;

        [DataMember]
        public double WindowTop { get; set; } = -1;

        [DataMember]
        public List<FavoriteFilter> FavoriteFilters { get; set; } = new List<FavoriteFilter>();

        // Content search settings
        [DataMember]
        public List<string> FullTextTargetExtensions { get; set; } = new List<string>();

        [DataMember]
        public long FullTextMaxFileSizeMB { get; set; } = 50;

        [DataMember]
        public bool ContentSearchIncludeFilename { get; set; } = true;

        /// <summary>
        /// 検索結果一覧の列順序。ヘッダー名のリスト（例: ["パス","名前","サイズ","更新日時"]）。
        /// nullまたは空の場合はデフォルト順序（名前→パス→サイズ→更新日時）。
        /// </summary>
        [DataMember]
        public List<string> ColumnOrder { get; set; }

        /// <summary>
        /// 検索履歴（MRU、最大20件、先頭が最新）。
        /// </summary>
        [DataMember]
        public List<string> SearchHistory { get; set; } = new List<string>();

        /// <summary>
        /// 検索履歴の記録を有効にするか（既定true）。
        /// </summary>
        [DataMember]
        public bool SearchHistoryEnabled { get; set; } = true;

        /// <summary>
        /// アプリのテーマ。"Light"（既定）または "Dark"。
        /// </summary>
        [DataMember]
        public string Theme { get; set; } = "Light";

        /// <summary>
        /// 設定ファイルを一時的に読めず既定値を返したときの印（保存しない）。SettingsService.Save はこれが立った物を書かない。
        /// </summary>
        public bool LoadFailed { get; set; }
    }

    [DataContract]
    public class FavoriteFilter
    {
        [DataMember]
        public string Name { get; set; }

        /// <summary>Extension filter e.g. ".pdf", ".docx"</summary>
        [DataMember]
        public string Extension { get; set; }

        /// <summary>Folder path filter e.g. "C:\Users\Documents"</summary>
        [DataMember]
        public string FolderPath { get; set; }

        /// <summary>Search keyword</summary>
        [DataMember]
        public string Keyword { get; set; }
    }

    [DataContract]
    public class DriveSettings
    {
        [DataMember]
        public string DriveLetter { get; set; }

        [DataMember]
        public bool Enabled { get; set; } = true;
    }

    [DataContract]
    public class NetworkDriveSettings
    {
        [DataMember]
        public string DriveLetter { get; set; }

        [DataMember]
        public string UncPath { get; set; }

        [DataMember]
        public bool Enabled { get; set; } = true;
    }

    [DataContract]
    public class CustomFolderSettings
    {
        [DataMember]
        public string FolderPath { get; set; }

        [DataMember]
        public bool Enabled { get; set; } = true;
    }
}
