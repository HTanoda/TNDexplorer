using System;
using System.Collections.ObjectModel;
using System.Linq;
using TNDexplorer.Core;
using TNDexplorer.Models;
using TNDexplorer.Services;

namespace TNDexplorer.ViewModels
{
    public class SettingsFavoriteItem : ViewModelBase
    {
        public string Name { get; set; }
        public string Extension { get; set; }
        public string FolderPath { get; set; }
        public string Keyword { get; set; }
    }

    public class CustomFolderItem : ViewModelBase
    {
        private bool _isSelected = true;
        private string _folderPath;

        public bool IsSelected
        {
            get => _isSelected;
            set => SetProperty(ref _isSelected, value);
        }

        public string FolderPath
        {
            get => _folderPath;
            set => SetProperty(ref _folderPath, value);
        }
    }

    public class SettingsViewModel : ViewModelBase
    {
        private static readonly string[] DefaultContentSearchExtensions = new[]
        {
            ".txt", ".csv", ".tsv", ".log", ".md", ".json", ".xml", ".html", ".htm",
            ".doc", ".xls", ".ppt", ".docx", ".xlsx", ".pptx", ".pdf", ".rtf",
        };

        private readonly SettingsService _settingsService;
        private readonly NetworkDriveDetector _detector;
        private AppSettings _settings;

        private int _maxSearchResults;
        private int _networkRescanIntervalMinutes;
        private string _excludePatternsText;
        private bool _excludeHiddenFiles;
        private bool _excludeSystemFiles;

        // Display settings
        private bool _alternateRowColors;
        private bool _groupByFiscalYear;

        // Search history settings
        private bool _searchHistoryEnabled;

        // Rescan settings
        private int _rescanModeIndex;
        private int _dailyRescanHour;
        private int _dailyRescanMinute;
        private bool _networkChangeMonitorEnabled;

        // Advanced settings
        private bool _isAdvancedEnabled;
        private bool _includeHiddenSystemFiles;

        // Content search settings
        private string _fullTextTargetExtensionsText;
        private long _fullTextMaxFileSizeMB;
        private bool _contentSearchIncludeFilename;

        // New favorite fields
        private string _newSettingsFavName = "";
        private string _newSettingsFavExt = "";
        private string _newSettingsFavFolder = "";
        private string _newSettingsFavKeyword = "";

        // Edit mode
        private bool _isEditingFavorite;
        private SettingsFavoriteItem _editingFavoriteItem;
        private string _favRegisterButtonText = "登録";

        // Snapshot of restart-requiring settings captured at load time
        private string _restartSnapshot;

        /// <summary>
        /// True when a setting that only takes effect on startup was changed by this Save.
        /// </summary>
        public bool RequiresRestart { get; private set; }

        public ObservableCollection<DriveSelectionItem> LocalDrives { get; }
            = new ObservableCollection<DriveSelectionItem>();

        public ObservableCollection<DriveSelectionItem> NetworkDrives { get; }
            = new ObservableCollection<DriveSelectionItem>();

        public ObservableCollection<SettingsFavoriteItem> SettingsFavorites { get; }
            = new ObservableCollection<SettingsFavoriteItem>();

        public ObservableCollection<CustomFolderItem> CustomFolders { get; }
            = new ObservableCollection<CustomFolderItem>();

        public int MaxSearchResults
        {
            get => _maxSearchResults;
            set => SetProperty(ref _maxSearchResults, value);
        }

        public int NetworkRescanIntervalMinutes
        {
            get => _networkRescanIntervalMinutes;
            set => SetProperty(ref _networkRescanIntervalMinutes, value);
        }

        public string ExcludePatternsText
        {
            get => _excludePatternsText;
            set => SetProperty(ref _excludePatternsText, value);
        }

        public bool ExcludeHiddenFiles
        {
            get => _excludeHiddenFiles;
            set => SetProperty(ref _excludeHiddenFiles, value);
        }

        public bool ExcludeSystemFiles
        {
            get => _excludeSystemFiles;
            set => SetProperty(ref _excludeSystemFiles, value);
        }

        public string NewSettingsFavName
        {
            get => _newSettingsFavName;
            set => SetProperty(ref _newSettingsFavName, value);
        }

        public string NewSettingsFavExt
        {
            get => _newSettingsFavExt;
            set => SetProperty(ref _newSettingsFavExt, value);
        }

        public string NewSettingsFavFolder
        {
            get => _newSettingsFavFolder;
            set => SetProperty(ref _newSettingsFavFolder, value);
        }

        public string NewSettingsFavKeyword
        {
            get => _newSettingsFavKeyword;
            set => SetProperty(ref _newSettingsFavKeyword, value);
        }

        public bool IsEditingFavorite
        {
            get => _isEditingFavorite;
            private set => SetProperty(ref _isEditingFavorite, value);
        }

        public string FavRegisterButtonText
        {
            get => _favRegisterButtonText;
            private set => SetProperty(ref _favRegisterButtonText, value);
        }

        public bool AlternateRowColors
        {
            get => _alternateRowColors;
            set => SetProperty(ref _alternateRowColors, value);
        }

        public bool GroupByFiscalYear
        {
            get => _groupByFiscalYear;
            set => SetProperty(ref _groupByFiscalYear, value);
        }

        public bool SearchHistoryEnabled
        {
            get => _searchHistoryEnabled;
            set => SetProperty(ref _searchHistoryEnabled, value);
        }

        /// <summary>
        /// Callback to clear the search history in the main window immediately.
        /// Set by App.xaml.cs before showing the dialog.
        /// </summary>
        public Action ClearSearchHistoryAction { get; set; }

        public int RescanModeIndex
        {
            get => _rescanModeIndex;
            set => SetProperty(ref _rescanModeIndex, value);
        }

        public int DailyRescanHour
        {
            get => _dailyRescanHour;
            set => SetProperty(ref _dailyRescanHour, value);
        }

        public int DailyRescanMinute
        {
            get => _dailyRescanMinute;
            set => SetProperty(ref _dailyRescanMinute, value);
        }

        public bool NetworkChangeMonitorEnabled
        {
            get => _networkChangeMonitorEnabled;
            set => SetProperty(ref _networkChangeMonitorEnabled, value);
        }

        /// <summary>
        /// Whether advanced settings (Interval mode, hidden/system file scan) are enabled.
        /// Controls UI enable/disable state of advanced options.
        /// </summary>
        public bool IsAdvancedEnabled
        {
            get => _isAdvancedEnabled;
            set
            {
                if (SetProperty(ref _isAdvancedEnabled, value))
                {
                    OnPropertyChanged(nameof(AdvancedToggleButtonText));
                    if (!value)
                    {
                        // Fallback: disable advanced options when turning off
                        DisableAdvancedSettings();
                    }
                }
            }
        }

        /// <summary>
        /// Button text that changes based on advanced settings state.
        /// </summary>
        public string AdvancedToggleButtonText
            => _isAdvancedEnabled ? "高度な設定を無効にする" : "高度な設定を有効にする";

        /// <summary>
        /// Combined checkbox: ON = include hidden/system files in scan.
        /// Maps to ExcludeHiddenFiles=false + ExcludeSystemFiles=false when ON.
        /// Only editable when IsAdvancedEnabled is true.
        /// </summary>
        public bool IncludeHiddenSystemFiles
        {
            get => _includeHiddenSystemFiles;
            set => SetProperty(ref _includeHiddenSystemFiles, value);
        }

        /// <summary>
        /// Callback to trigger manual rescan from the settings dialog.
        /// Set by App.xaml.cs before showing the dialog.
        /// </summary>
        public Action ManualRescanAction { get; set; }

        /// <summary>
        /// Callback to trigger rescan for a single custom folder.
        /// Set by App.xaml.cs before showing the dialog.
        /// </summary>
        public Action<string> RescanCustomFolderAction { get; set; }

        public string FullTextTargetExtensionsText
        {
            get => _fullTextTargetExtensionsText;
            set => SetProperty(ref _fullTextTargetExtensionsText, value);
        }

        public long FullTextMaxFileSizeMB
        {
            get => _fullTextMaxFileSizeMB;
            set => SetProperty(ref _fullTextMaxFileSizeMB, value);
        }

        public bool ContentSearchIncludeFilename
        {
            get => _contentSearchIncludeFilename;
            set => SetProperty(ref _contentSearchIncludeFilename, value);
        }

        /// <summary>
        /// コンストラクターで設定ファイルを読めなかった（既定値で開いている）。true なら画面を開かない。
        /// </summary>
        public bool LoadFailed => _settings.LoadFailed;

        public RelayCommand RefreshDrivesCommand { get; }
        public RelayCommand SaveCommand { get; }
        public RelayCommand ClearSearchHistoryCommand { get; }

        public SettingsViewModel(SettingsService settingsService)
        {
            _settingsService = settingsService;
            _detector = new NetworkDriveDetector();

            RefreshDrivesCommand = new RelayCommand(RefreshDrives);
            SaveCommand = new RelayCommand(Save);
            ClearSearchHistoryCommand = new RelayCommand(ClearSearchHistory);

            LoadSettings();
        }

        private void LoadSettings()
        {
            _settings = _settingsService.Load();
            MaxSearchResults = _settings.MaxSearchResults;
            NetworkRescanIntervalMinutes = _settings.NetworkRescanIntervalMinutes;
            ExcludeHiddenFiles = _settings.ExcludeHiddenFiles;
            ExcludeSystemFiles = _settings.ExcludeSystemFiles;
            ExcludePatternsText = string.Join("\n", _settings.ExcludePatterns ?? Enumerable.Empty<string>());
            AlternateRowColors = _settings.AlternateRowColors;
            GroupByFiscalYear = _settings.GroupByFiscalYear;
            SearchHistoryEnabled = _settings.SearchHistoryEnabled;

            // Rescan settings
            RescanModeIndex = (int)_settings.RescanMode;
            DailyRescanHour = _settings.DailyRescanHour;
            DailyRescanMinute = _settings.DailyRescanMinute;
            NetworkChangeMonitorEnabled = _settings.NetworkChangeMonitorEnabled;

            // Advanced settings
            _isAdvancedEnabled = _settings.AdvancedSettingsEnabled;
            OnPropertyChanged(nameof(IsAdvancedEnabled));
            OnPropertyChanged(nameof(AdvancedToggleButtonText));
            // Combined checkbox: ON means hidden+system files are NOT excluded
            _includeHiddenSystemFiles = !_settings.ExcludeHiddenFiles && !_settings.ExcludeSystemFiles;
            OnPropertyChanged(nameof(IncludeHiddenSystemFiles));

            // Content search settings
            FullTextMaxFileSizeMB = _settings.FullTextMaxFileSizeMB;
            ContentSearchIncludeFilename = _settings.ContentSearchIncludeFilename;
            var ftsExts = _settings.FullTextTargetExtensions;
            if (ftsExts == null || ftsExts.Count == 0)
                ftsExts = new System.Collections.Generic.List<string>(DefaultContentSearchExtensions);
            FullTextTargetExtensionsText = string.Join("; ", ftsExts);

            RefreshDrives();
            LoadFavorites();
            LoadCustomFolders();

            _restartSnapshot = BuildRestartSnapshot();
        }

        /// <summary>
        /// Builds a normalized string of settings that only take effect on startup:
        /// local drive selection, custom folders (path+enabled, order-independent),
        /// exclude folders, rescan schedule, and network change monitoring.
        /// </summary>
        private string BuildRestartSnapshot()
        {
            var drives = string.Join(",", LocalDrives
                .OrderBy(d => d.DriveLetter, StringComparer.OrdinalIgnoreCase)
                .Select(d => d.DriveLetter + "=" + d.IsSelected));

            var folders = string.Join(",", CustomFolders
                .Select(f => (f.FolderPath ?? "") + "=" + f.IsSelected)
                .OrderBy(s => s, StringComparer.OrdinalIgnoreCase));

            bool monitor = IsAdvancedEnabled && NetworkChangeMonitorEnabled;

            return string.Join("|",
                drives,
                folders,
                "exclude=" + string.Join("\n", ParseExcludePatterns()),
                "advanced=" + IsAdvancedEnabled,
                "mode=" + RescanModeIndex,
                "hour=" + DailyRescanHour,
                "minute=" + DailyRescanMinute,
                "interval=" + NetworkRescanIntervalMinutes,
                "monitor=" + monitor,
                "max=" + MaxSearchResults);
        }

        private void LoadCustomFolders()
        {
            CustomFolders.Clear();
            if (_settings.CustomFolders != null)
            {
                foreach (var f in _settings.CustomFolders)
                {
                    CustomFolders.Add(new CustomFolderItem
                    {
                        FolderPath = f.FolderPath,
                        IsSelected = f.Enabled,
                    });
                }
            }
        }

        public void AddCustomFolder(string folderPath)
        {
            if (string.IsNullOrWhiteSpace(folderPath)) return;

            // ドライブレター (K:\...) → UNCパスに自動変換
            // 管理者昇格プロセスからはVBS非永続マッピングのドライブが見えないため
            if (folderPath.Length >= 2 && folderPath[1] == ':')
            {
                string driveLetter = folderPath.Substring(0, 2);
                string uncBase = NetworkDriveDetector.GetUncPath(driveLetter);
                if (!string.IsNullOrEmpty(uncBase))
                {
                    string remainder = folderPath.Length > 2 ? folderPath.Substring(2) : "";
                    folderPath = (uncBase.TrimEnd('\\') + remainder).TrimEnd('\\');
                }
            }

            // 末尾の \ だけが違う行を別の対象にしない (ドライブの根 C:\ は落とさない)
            if (folderPath.Length > 3) folderPath = folderPath.TrimEnd('\\');

            // Avoid duplicates
            foreach (var existing in CustomFolders)
            {
                if (string.Equals(existing.FolderPath, folderPath, System.StringComparison.OrdinalIgnoreCase))
                    return;
            }
            CustomFolders.Add(new CustomFolderItem
            {
                FolderPath = folderPath,
                IsSelected = true,
            });
        }

        public void RemoveCustomFolders(System.Collections.Generic.IList<CustomFolderItem> items)
        {
            foreach (var item in items)
            {
                CustomFolders.Remove(item);
            }
        }

        private void LoadFavorites()
        {
            SettingsFavorites.Clear();
            if (_settings.FavoriteFilters != null)
            {
                foreach (var f in _settings.FavoriteFilters)
                {
                    SettingsFavorites.Add(new SettingsFavoriteItem
                    {
                        Name = f.Name,
                        Extension = f.Extension,
                        FolderPath = f.FolderPath,
                        Keyword = f.Keyword,
                    });
                }
            }
        }

        public void BeginEditFavorite(SettingsFavoriteItem item)
        {
            _editingFavoriteItem = item;
            IsEditingFavorite = true;
            FavRegisterButtonText = "上書き保存";

            // Populate input fields with selected item's data
            NewSettingsFavName = item.Name;
            NewSettingsFavExt = item.Extension;
            NewSettingsFavFolder = item.FolderPath;
            NewSettingsFavKeyword = item.Keyword;
        }

        public void CancelEditFavorite()
        {
            _editingFavoriteItem = null;
            IsEditingFavorite = false;
            FavRegisterButtonText = "登録";

            NewSettingsFavName = "";
            NewSettingsFavExt = "";
            NewSettingsFavFolder = "";
            NewSettingsFavKeyword = "";
        }

        public void AddOrUpdateSettingsFavorite()
        {
            if (IsEditingFavorite && _editingFavoriteItem != null)
            {
                // Update existing item
                string name = NewSettingsFavName;
                if (string.IsNullOrWhiteSpace(name))
                {
                    name = GenerateAutoName();
                }

                _editingFavoriteItem.Name = name;
                _editingFavoriteItem.Extension = _newSettingsFavExt;
                _editingFavoriteItem.FolderPath = _newSettingsFavFolder;
                _editingFavoriteItem.Keyword = _newSettingsFavKeyword;

                // Refresh the ListView by replacing the item
                int idx = SettingsFavorites.IndexOf(_editingFavoriteItem);
                if (idx >= 0)
                {
                    SettingsFavorites.RemoveAt(idx);
                    SettingsFavorites.Insert(idx, new SettingsFavoriteItem
                    {
                        Name = name,
                        Extension = _newSettingsFavExt,
                        FolderPath = _newSettingsFavFolder,
                        Keyword = _newSettingsFavKeyword,
                    });
                }

                CancelEditFavorite();
            }
            else
            {
                // Add new item
                AddSettingsFavorite();
            }
        }

        public void AddSettingsFavorite()
        {
            string name = NewSettingsFavName;
            if (string.IsNullOrWhiteSpace(name))
            {
                name = GenerateAutoName();
            }

            SettingsFavorites.Add(new SettingsFavoriteItem
            {
                Name = name,
                Extension = _newSettingsFavExt,
                FolderPath = _newSettingsFavFolder,
                Keyword = _newSettingsFavKeyword,
            });

            NewSettingsFavName = "";
            NewSettingsFavExt = "";
            NewSettingsFavFolder = "";
            NewSettingsFavKeyword = "";
        }

        private string GenerateAutoName()
        {
            var parts = new System.Collections.Generic.List<string>();
            if (!string.IsNullOrEmpty(_newSettingsFavExt)) parts.Add(_newSettingsFavExt);
            if (!string.IsNullOrEmpty(_newSettingsFavFolder))
                parts.Add(System.IO.Path.GetFileName(_newSettingsFavFolder));
            if (!string.IsNullOrEmpty(_newSettingsFavKeyword)) parts.Add(_newSettingsFavKeyword);
            return parts.Count > 0 ? string.Join(" + ", parts) : "フィルタ " + (SettingsFavorites.Count + 1);
        }

        private void RefreshDrives()
        {
            LocalDrives.Clear();

            var localDrives = _detector.DetectLocalNtfsDrives();
            foreach (var drive in localDrives)
            {
                var existing = _settings.LocalDrives?.FirstOrDefault(
                    d => d.DriveLetter == drive.DriveLetter);

                LocalDrives.Add(new DriveSelectionItem
                {
                    DriveLetter = drive.DriveLetter,
                    DisplayName = drive.DisplayName,
                    SizeInfo = drive.SizeDisplay,
                    IsNetwork = false,
                    IsSelected = existing?.Enabled ?? true,
                });
            }
        }

        private void Save()
        {
            var corrections = new System.Collections.Generic.List<string>();

            void ClampInt(string label, int min, int max, Func<int> getter, Action<int> setter)
            {
                var value = getter();
                var clamped = Math.Max(min, Math.Min(max, value));
                if (clamped != value)
                {
                    setter(clamped);
                    corrections.Add($"{label}: {clamped}");
                }
            }

            void ClampLong(string label, long min, long max, Func<long> getter, Action<long> setter)
            {
                var value = getter();
                var clamped = Math.Max(min, Math.Min(max, value));
                if (clamped != value)
                {
                    setter(clamped);
                    corrections.Add($"{label}: {clamped}");
                }
            }

            ClampInt("検索結果の最大表示件数", 1, 1000000, () => MaxSearchResults, v => MaxSearchResults = v);
            ClampInt("日次リスキャン時刻（時）", 0, 23, () => DailyRescanHour, v => DailyRescanHour = v);
            ClampInt("日次リスキャン時刻（分）", 0, 59, () => DailyRescanMinute, v => DailyRescanMinute = v);
            ClampInt("ネットワーク再スキャン間隔（分）", 180, 10080, () => NetworkRescanIntervalMinutes, v => NetworkRescanIntervalMinutes = v);
            ClampLong("全文検索の最大対象ファイルサイズ（MB）", 1, 2048, () => FullTextMaxFileSizeMB, v => FullTextMaxFileSizeMB = v);

            if (corrections.Count > 0)
            {
                System.Windows.MessageBox.Show(
                    "入力値が範囲外だったため修正しました:\n" + string.Join("\n", corrections),
                    "設定値の修正",
                    System.Windows.MessageBoxButton.OK,
                    System.Windows.MessageBoxImage.Information);
            }

            _settings.LocalDrives = LocalDrives.Select(d => new DriveSettings
            {
                DriveLetter = d.DriveLetter,
                Enabled = d.IsSelected,
            }).ToList();

            _settings.MaxSearchResults = MaxSearchResults;
            _settings.NetworkRescanIntervalMinutes = NetworkRescanIntervalMinutes;

            // Advanced settings: save combined hidden/system checkbox
            _settings.AdvancedSettingsEnabled = IsAdvancedEnabled;
            if (IsAdvancedEnabled)
            {
                // When advanced is ON, use the combined checkbox value
                _settings.ExcludeHiddenFiles = !IncludeHiddenSystemFiles;
                _settings.ExcludeSystemFiles = !IncludeHiddenSystemFiles;
            }
            else
            {
                // When advanced is OFF, always exclude hidden/system (safe default)
                _settings.ExcludeHiddenFiles = true;
                _settings.ExcludeSystemFiles = true;
            }

            _settings.ExcludePatterns = ParseExcludePatterns();

            // Save favorites from the settings tab
            _settings.FavoriteFilters = SettingsFavorites.Select(f => new FavoriteFilter
            {
                Name = f.Name,
                Extension = f.Extension,
                FolderPath = f.FolderPath,
                Keyword = f.Keyword,
            }).ToList();

            // Save custom folders
            _settings.CustomFolders = CustomFolders.Select(f => new CustomFolderSettings
            {
                FolderPath = f.FolderPath,
                Enabled = f.IsSelected,
            }).ToList();

            // Save display settings
            _settings.AlternateRowColors = AlternateRowColors;
            _settings.GroupByFiscalYear = GroupByFiscalYear;

            // Save search history settings
            _settings.SearchHistoryEnabled = SearchHistoryEnabled;

            // Save rescan settings (with Interval minimum enforcement)
            _settings.RescanMode = (RescanMode)RescanModeIndex;
            _settings.DailyRescanHour = DailyRescanHour;
            _settings.DailyRescanMinute = DailyRescanMinute;
            // リアルタイム監視は高度な設定が有効なときだけ保存（多人数環境のサーバ負荷に配慮）
            _settings.NetworkChangeMonitorEnabled = IsAdvancedEnabled && NetworkChangeMonitorEnabled;

            // Save content search settings
            _settings.FullTextMaxFileSizeMB = FullTextMaxFileSizeMB;
            _settings.ContentSearchIncludeFilename = ContentSearchIncludeFilename;
            _settings.FullTextTargetExtensions = (FullTextTargetExtensionsText ?? "")
                .Split(new[] { ';', ',', '\n', '\r' }, System.StringSplitOptions.RemoveEmptyEntries)
                .Select(s => s.Trim())
                .Where(s => !string.IsNullOrEmpty(s))
                .ToList();

            _settings.IsFirstRun = false;
            // 画面が編集しない項目は、開いている間にほかの場所が書くので最新を引き継ぐ。読めなかったときは開いたときの値のまま
            var latest = _settingsService.Load();
            if (!latest.LoadFailed)
            {
                _settings.SearchHistory = latest.SearchHistory;
                _settings.LastRescanTimestamp = latest.LastRescanTimestamp;
                _settings.Theme = latest.Theme;
                _settings.ColumnOrder = latest.ColumnOrder;
            }
            _settingsService.Save(_settings);

            var newSnapshot = BuildRestartSnapshot();
            RequiresRestart = !string.Equals(newSnapshot, _restartSnapshot, StringComparison.Ordinal);
            _restartSnapshot = newSnapshot;
        }

        private System.Collections.Generic.List<string> ParseExcludePatterns()
        {
            return (ExcludePatternsText ?? "")
                .Split(new[] { '\n', '\r' }, System.StringSplitOptions.RemoveEmptyEntries)
                .Select(s => s.Trim())
                .Where(s => !string.IsNullOrEmpty(s))
                .ToList();
        }

        private void ClearSearchHistory()
        {
            var confirm = System.Windows.MessageBox.Show(
                "検索履歴をすべて削除しますか？",
                "検索履歴の削除",
                System.Windows.MessageBoxButton.YesNo,
                System.Windows.MessageBoxImage.Question);
            if (confirm != System.Windows.MessageBoxResult.Yes) return;

            var fresh = _settingsService.Load();
            fresh.SearchHistory = new System.Collections.Generic.List<string>();
            _settingsService.Save(fresh);

            ClearSearchHistoryAction?.Invoke();

            System.Windows.MessageBox.Show(
                "検索履歴を削除しました。",
                "検索履歴の削除",
                System.Windows.MessageBoxButton.OK,
                System.Windows.MessageBoxImage.Information);
        }

        /// <summary>
        /// Fallback when advanced settings are disabled:
        /// - If Interval mode was selected, revert to Daily mode
        /// - Turn off hidden/system file scanning
        /// </summary>
        private void DisableAdvancedSettings()
        {
            // If currently on Interval mode (index 1), fall back to Daily (index 0)
            if (RescanModeIndex == 1)
            {
                RescanModeIndex = 0;
            }
            // Turn off hidden/system file scanning
            IncludeHiddenSystemFiles = false;
            // Turn off network real-time monitoring (advanced-only option)
            NetworkChangeMonitorEnabled = false;
        }

        public AppSettings GetCurrentSettings()
        {
            Save();
            return _settings;
        }

    }
}
