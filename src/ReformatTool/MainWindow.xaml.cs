using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Microsoft.Win32;
using ReformatTool.Core;

namespace ReformatTool
{
    public partial class MainWindow : Window
    {
        private readonly StartupOptions _options;
        private readonly List<ModuleItem> _backupItems = new List<ModuleItem>();
        private readonly List<ModuleItem> _restoreItems = new List<ModuleItem>();
        private readonly ObservableCollection<ModuleSection> _backupSections = new ObservableCollection<ModuleSection>();
        private readonly ObservableCollection<ModuleSection> _restoreSections = new ObservableCollection<ModuleSection>();
        private readonly Progress<EngineEvent> _progress;
        private readonly Reporter _uiLog;
        private readonly Paragraph _logParagraph;
        private List<ModuleDefinition> _modules = new List<ModuleDefinition>();
        private AppSettings _settings = new AppSettings();
        private BackupManifest _restoreManifest;
        private bool _busy;
        private bool _backupPathIsCustom;
        private bool _settingPath;

        private static readonly Dictionary<LogLevel, Brush> LevelBrushes = new Dictionary<LogLevel, Brush>
        {
            { LogLevel.Info, Hex("#C9C9D4") },
            { LogLevel.Step, Hex("#8FB0FF") },
            { LogLevel.Success, Hex("#4CC38A") },
            { LogLevel.Warn, Hex("#F2B84B") },
            { LogLevel.Error, Hex("#FF6B6B") },
        };

        public MainWindow(StartupOptions options)
        {
            InitializeComponent();
            _options = options;
            _progress = new Progress<EngineEvent>(OnEngineEvent);
            _uiLog = new Reporter(_progress);
            _logParagraph = (Paragraph)LogBox.Document.Blocks.FirstBlock;

            BackupList.ItemsSource = _backupSections;
            RestoreList.ItemsSource = _restoreSections;
            Height = Math.Min(Height, SystemParameters.WorkArea.Height - 20);   // fit smaller screens
            TabBackup.Checked += (s, e) => ShowTab(restore: false);
            TabRestore.Checked += (s, e) => ShowTab(restore: true);

            VersionText.Text = "v" + ReformatEngine.Version;
            _modules = ModuleLoader.Load(_uiLog, options.ModulesFolder);
            _settings = AppSettings.Load();
            FillBackupList();
            SetBackupPath(DefaultBackupPath(), custom: false);
            PreloadNewestBackup();

            if (options.Tab == "restore") TabRestore.IsChecked = true; else TabBackup.IsChecked = true;
            _uiLog.Log($"Reformat Tool v{ReformatEngine.Version} ready - {_modules.Count} item(s) available.");
        }

        // =====================================================================
        //  Helpers
        // =====================================================================

        private static SolidColorBrush Hex(string hex)
        {
            var brush = new SolidColorBrush((Color)ColorConverter.ConvertFromString(hex));
            brush.Freeze();
            return brush;
        }

        private MessageBoxResult Ask(string text, MessageBoxImage icon = MessageBoxImage.Information, MessageBoxButton buttons = MessageBoxButton.OK) =>
            MessageBox.Show(this, text, "Reformat Tool", buttons, icon);

        private void ShowTab(bool restore)
        {
            BackupPanel.Visibility = restore ? Visibility.Collapsed : Visibility.Visible;
            RestorePanel.Visibility = restore ? Visibility.Visible : Visibility.Collapsed;
        }

        private void AddLogLine(string text, LogLevel level = LogLevel.Info)
        {
            var run = new Run(text) { Foreground = LevelBrushes[level] };
            if (level == LogLevel.Step) run.FontWeight = FontWeights.SemiBold;
            if (_logParagraph.Inlines.Count > 0) _logParagraph.Inlines.Add(new LineBreak());
            _logParagraph.Inlines.Add(run);
            LogBox.ScrollToEnd();
        }

        private void OnEngineEvent(EngineEvent e)
        {
            if (e.IsProgress)
            {
                ProgressBar.Value = e.Percent;
                if (!string.IsNullOrEmpty(e.Text)) StatusText.Text = e.Text;
            }
            else
            {
                AddLogLine(e.Text, e.Level);
            }
        }

        private void SetBusy(bool busy)
        {
            _busy = busy;
            foreach (UIElement element in new UIElement[] { TabBackup, TabRestore, BackupAll, BackupNone, BackupList, BackupPath,
                                                            BackupBrowse, BackupRun, RestoreBrowse, RestoreAll, RestoreNone,
                                                            RestoreList, RestoreSafety })
                element.IsEnabled = !busy;
            if (busy) RestoreRun.IsEnabled = false; else UpdateRestoreButton();
            BackupRun.IsEnabled = !busy && _modules.Count > 0;
            Cursor = busy ? Cursors.AppStarting : null;
        }

        private static List<string> CheckedIds(IEnumerable<ModuleItem> items) =>
            items.Where(i => i.IsEnabled && i.IsChecked).Select(i => i.Id).ToList();

        private static string DefaultBackupPath() =>
            Path.Combine(AppPaths.BackupsFolder, $"ReformatBackup_{Environment.MachineName}_{DateTime.Now:yyyy-MM-dd_HHmm}.zip");

        private void SetBackupPath(string path, bool custom)
        {
            _settingPath = true;
            BackupPath.Text = path;
            _settingPath = false;
            _backupPathIsCustom = custom;
            UpdateDriveWarning();
        }

        private void UpdateDriveWarning()
        {
            bool show = false;
            try
            {
                var path = BackupPath.Text.Trim();
                if (path.Length > 0)
                {
                    var root = Path.GetPathRoot(Path.GetFullPath(path)).TrimEnd('\\');
                    var systemDrive = Path.GetPathRoot(Environment.SystemDirectory).TrimEnd('\\');
                    show = string.Equals(root, systemDrive, StringComparison.OrdinalIgnoreCase);
                }
            }
            catch { }
            BackupDriveWarning.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
        }

        private static void OpenInExplorer(string path, bool select = false)
        {
            var args = select ? $"/select,\"{path}\"" : $"\"{path}\"";
            Process.Start(new ProcessStartInfo("explorer.exe", args) { UseShellExecute = true })?.Dispose();
        }

        // =====================================================================
        //  Lists
        // =====================================================================

        private void FillBackupList()
        {
            _backupItems.Clear();
            var grouped = new List<KeyValuePair<string, ModuleItem>>();
            foreach (var module in _modules)
            {
                bool present = ReformatEngine.IsPresent(module);
                var picked = _settings.ManualFiles.TryGetValue(module.Id, out var files) ? files.Where(File.Exists).ToList() : new List<string>();
                var item = new ModuleItem
                {
                    Id = module.Id,
                    Name = module.Name,
                    Description = module.Description,
                    Module = module,
                    HasManual = module.Manual != null,
                    ManualInstructions = module.Manual?.Instructions,
                    ManualFiles = picked,
                    IsChecked = present && (module.HasAutomaticParts || picked.Count > 0),
                };
                (item.Status, item.StatusKind) = StatusFor(module, present);
                item.PropertyChanged += BackupItem_PropertyChanged;
                _backupItems.Add(item);
                grouped.Add(new KeyValuePair<string, ModuleItem>(module.Category, item));
            }
            _backupSections.Clear();
            foreach (var section in ModuleSection.Group(grouped)) _backupSections.Add(section);
            if (_modules.Count == 0)
            {
                BackupEmpty.Text = "No backup items were loaded. Check the activity log below.";
                BackupEmpty.Visibility = Visibility.Visible;
                BackupRun.IsEnabled = false;
            }
            foreach (var item in _backupItems) ComputeSize(item);
            UpdateSelectedSize();
        }

        private static (string Text, string Kind) StatusFor(ModuleDefinition module, bool present)
        {
            if (!module.HasAutomaticParts && module.DetectPaths.Count == 0) return ("Manual", "Warn");
            return present ? ("Found", "Good") : ("Not on this PC", "Muted");
        }

        /// <summary>Works out an item's size in the background (folders can hold thousands of files).</summary>
        private async void ComputeSize(ModuleItem item)
        {
            item.SizeBytes = null;
            item.SizeText = "Calculating...";
            var module = item.Module;
            var files = item.ManualFiles.ToList();
            long bytes;
            try { bytes = await Task.Run(() => ReformatEngine.EstimateSize(module, files)); }
            catch { item.SizeText = ""; item.SizeBytes = 0; return; }
            item.SizeBytes = bytes;
            bool nothingYet = !module.HasAutomaticParts && files.Count == 0;   // manual-only, no file picked
            item.SizeText = nothingYet ? "" : SizeLabel(bytes, module.Folders.Count > 0 || files.Count > 0, ReformatEngine.IsPresent(module) || files.Count > 0);
        }

        private static string SizeLabel(long bytes, bool hasFiles, bool present)
        {
            if (!present) return "";
            if (bytes < 1024 * 1024) return hasFiles && bytes == 0 ? "Empty" : "Under 1 MB";
            return Format.Size(bytes);
        }

        private void BackupItem_PropertyChanged(object sender, PropertyChangedEventArgs e)
        {
            if (e.PropertyName == nameof(ModuleItem.IsChecked) || e.PropertyName == nameof(ModuleItem.SizeBytes)) UpdateSelectedSize();
        }

        private void UpdateSelectedSize()
        {
            var selected = _backupItems.Where(i => i.IsChecked && i.IsEnabled).ToList();
            if (selected.Count == 0) { SelectedSize.Text = "Nothing selected"; return; }
            var total = selected.Any(i => i.SizeBytes == null)
                ? "calculating size..."
                : Format.Size(selected.Sum(i => i.SizeBytes ?? 0));
            SelectedSize.Text = $"{selected.Count} selected  |  {total}";
        }

        private long SelectedBytes() => _backupItems.Where(i => i.IsChecked && i.IsEnabled).Sum(i => i.SizeBytes ?? 0);

        private void PreloadNewestBackup()
        {
            try
            {
                if (!Directory.Exists(AppPaths.BackupsFolder)) return;
                var newest = new DirectoryInfo(AppPaths.BackupsFolder).GetFiles("*.zip")
                    .Where(f => !f.Name.StartsWith("SafetyBackup_", StringComparison.OrdinalIgnoreCase))
                    .OrderByDescending(f => f.LastWriteTime).FirstOrDefault();
                if (newest != null) OpenRestoreFile(newest.FullName);
            }
            catch { }
        }

        private void OpenRestoreFile(string path)
        {
            RestorePath.Text = path;
            foreach (var item in _restoreItems) item.PropertyChanged -= RestoreItem_PropertyChanged;
            _restoreItems.Clear();
            _restoreSections.Clear();
            RestoreList.Visibility = Visibility.Collapsed;
            RestorePlaceholder.Visibility = Visibility.Visible;
            _restoreManifest = null;
            RestoreInfo.Foreground = (Brush)FindResource("Muted");

            BackupManifest manifest;
            try { manifest = ReformatEngine.ReadManifest(path); }
            catch (Exception ex)
            {
                RestoreInfo.Text = ex.Message;
                RestoreInfo.Foreground = LevelBrushes[LogLevel.Error];
                UpdateRestoreButton();
                return;
            }

            var when = manifest.Created?.ToLocalTime().ToString("dddd, MMMM d, yyyy 'at' h:mm tt") ?? "an unknown date";
            var size = Format.Size(new FileInfo(path).Length);
            RestoreInfo.Text = $"Made {when} on {manifest.ComputerName}  |  {manifest.Windows}  |  {size}";

            var inBackup = new HashSet<string>(manifest.Modules.Select(m => m.Id), StringComparer.OrdinalIgnoreCase);
            var grouped = new List<KeyValuePair<string, ModuleItem>>();
            foreach (var module in _modules)
            {
                bool has = inBackup.Contains(module.Id);
                grouped.Add(new KeyValuePair<string, ModuleItem>(module.Category, new ModuleItem
                {
                    Id = module.Id,
                    Name = module.Name,
                    Description = module.Description,
                    Module = module,
                    Status = has ? "In backup" : "Not in backup",
                    StatusKind = has ? "Good" : "Muted",
                    SizeText = has && manifest.ModuleSizes.TryGetValue(module.Id, out var bytes) ? SizeLabel(bytes, false, true) : "",
                    IsEnabled = has,
                    IsChecked = has,
                }));
            }
            foreach (var orphan in manifest.Modules.Where(m => !_modules.Any(x => string.Equals(x.Id, m.Id, StringComparison.OrdinalIgnoreCase))))
            {
                grouped.Add(new KeyValuePair<string, ModuleItem>("Other", new ModuleItem
                {
                    Id = orphan.Id,
                    Name = orphan.Name ?? orphan.Id,
                    Description = "This backup has it, but this version of the tool doesn't know how to restore it.",
                    Status = "Unknown item",
                    StatusKind = "Warn",
                    IsEnabled = false,
                }));
            }
            _restoreItems.AddRange(grouped.Select(g => g.Value));
            foreach (var section in ModuleSection.Group(grouped)) _restoreSections.Add(section);
            foreach (var item in _restoreItems) item.PropertyChanged += RestoreItem_PropertyChanged;
            RestoreList.Visibility = Visibility.Visible;
            RestorePlaceholder.Visibility = Visibility.Collapsed;
            _restoreManifest = manifest;
            UpdateRestoreButton();
        }

        private void RestoreItem_PropertyChanged(object sender, PropertyChangedEventArgs e) => UpdateRestoreButton();

        private void UpdateRestoreButton() =>
            RestoreRun.IsEnabled = !_busy && _restoreManifest != null && CheckedIds(_restoreItems).Count > 0;

        // =====================================================================
        //  Back up
        // =====================================================================

        private async void BackupRun_Click(object sender, RoutedEventArgs e)
        {
            var ids = CheckedIds(_backupItems);
            if (ids.Count == 0) { Ask("Tick at least one thing to back up.", MessageBoxImage.Warning); return; }

            var destination = BackupPath.Text.Trim();
            if (destination.Length == 0) { Ask("Choose where to save the backup.", MessageBoxImage.Warning); return; }
            if (!destination.EndsWith(".zip", StringComparison.OrdinalIgnoreCase)) destination += ".zip";
            try { destination = Path.GetFullPath(destination); }
            catch { Ask("That save location isn't a valid path.", MessageBoxImage.Warning); return; }
            if (File.Exists(destination) &&
                Ask($"{destination} already exists.\n\nReplace it?", MessageBoxImage.Question, MessageBoxButton.YesNo) != MessageBoxResult.Yes)
                return;

            var modules = _modules.Where(m => ids.Contains(m.Id)).ToList();
            var manualFiles = _backupItems.Where(i => ids.Contains(i.Id) && i.HasManualFiles)
                                          .ToDictionary(i => i.Id, i => i.ManualFiles.ToList(), StringComparer.OrdinalIgnoreCase);

            // Manual steps not done yet
            var missing = _backupItems.Where(i => ids.Contains(i.Id) && i.HasManual && !i.HasManualFiles).Select(i => i.Name).ToList();
            if (missing.Count > 0 &&
                Ask("No exported file has been picked for:\n\n    - " + string.Join("\n    - ", missing) +
                    "\n\nThose manual parts will be skipped. Back up anyway?", MessageBoxImage.Question, MessageBoxButton.YesNo) != MessageBoxResult.Yes)
                return;

            // Enough room?
            try
            {
                var root = Path.GetPathRoot(destination);
                if (!root.StartsWith(@"\\"))
                {
                    var free = new DriveInfo(root).AvailableFreeSpace;
                    var needed = SelectedBytes();
                    if (needed > free &&
                        Ask($"The selected items add up to {Format.Size(needed)}, but {root} only has {Format.Size(free)} free. " +
                            "The zip may be a bit smaller than that, but it might not fit.\n\nTry anyway?", MessageBoxImage.Warning, MessageBoxButton.YesNo) != MessageBoxResult.Yes)
                        return;
                }
            }
            catch { }

            // Apps whose data must not change while it's copied (e.g. Signal's database)
            var mustClose = modules.Where(m => m.CloseDuringBackup && ProcessTools.Find(m.Processes).Count > 0).ToList();
            if (mustClose.Count > 0 &&
                Ask("These apps will be closed during the backup so their data is copied safely, then started again:\n\n    - " +
                    string.Join("\n    - ", mustClose.Select(m => m.Name)) + "\n\nContinue?", MessageBoxImage.Question, MessageBoxButton.YesNo) != MessageBoxResult.Yes)
                return;

            SetBusy(true);
            var restartIds = await CloseAppsAsync(mustClose, "back up");
            if (restartIds == null) { SetBusy(false); StatusText.Text = "Backup cancelled"; return; }

            AddLogLine("");
            AddLogLine($"Starting backup of {modules.Count} item(s)", LogLevel.Step);
            ProgressBar.Value = 0;

            BackupResult result = null;
            Exception error = null;
            try
            {
                var engine = new ReformatEngine(new Reporter(_progress));
                var options = new BackupOptions { ManualFiles = manualFiles };
                result = await Task.Run(() => engine.Backup(modules, destination, options));
            }
            catch (Exception ex) { error = ex; }
            finally
            {
                foreach (var id in restartIds) ProcessTools.StartApp(_modules.First(m => m.Id == id), _uiLog);
                SetBusy(false);
            }

            if (error != null || result == null)
            {
                var message = error?.Message ?? "Unknown error.";
                AddLogLine(message, LogLevel.Error);
                StatusText.Text = "Backup failed";
                Ask("The backup failed:\n\n" + message, MessageBoxImage.Error);
                return;
            }

            StatusText.Text = "Backup complete";
            if (!_backupPathIsCustom) SetBackupPath(DefaultBackupPath(), custom: false);
            OpenRestoreFile(result.Path);
            var note = result.Modules.Any(m => m.Status != ModuleStatus.Done)
                ? "\n\nSome items had problems or were skipped - check the activity log." : "";
            if (Ask($"Backup complete!\n\n{result.Path}\n{Format.Size(result.Size)}{note}\n\nOpen the folder?",
                    MessageBoxImage.Information, MessageBoxButton.YesNo) == MessageBoxResult.Yes)
                OpenInExplorer(result.Path, select: true);
        }

        /// <summary>
        /// Closes the apps for these modules. Returns the ones to start again afterwards,
        /// or null if the user cancelled (anything already closed is started again).
        /// </summary>
        private async Task<List<string>> CloseAppsAsync(IEnumerable<ModuleDefinition> modules, string verb)
        {
            var closed = new List<string>();
            foreach (var module in modules)
            {
                StatusText.Text = $"Closing {module.Name}...";
                while (true)
                {
                    var left = await Task.Run(() => ProcessTools.StopAll(module.Processes));
                    if (left.Count == 0) { closed.Add(module.Id); break; }

                    var answer = Ask(
                        $"Reformat Tool couldn't close {module.Name}. It's probably running as administrator.\n\n" +
                        "Please exit it yourself (right-click its icon in the system tray, then Exit).\n\n" +
                        "Yes:  I've closed it, check again\n" +
                        $"No:  {verb} anyway\n" +
                        "Cancel:  stop",
                        MessageBoxImage.Warning, MessageBoxButton.YesNoCancel);
                    if (answer == MessageBoxResult.Cancel)
                    {
                        foreach (var id in closed) ProcessTools.StartApp(_modules.First(m => m.Id == id), _uiLog);
                        return null;
                    }
                    if (answer == MessageBoxResult.No) break;
                }
            }
            return closed;
        }

        // =====================================================================
        //  Restore
        // =====================================================================

        private async void RestoreRun_Click(object sender, RoutedEventArgs e)
        {
            if (_restoreManifest == null) return;
            var ids = CheckedIds(_restoreItems);
            if (ids.Count == 0) { Ask("Tick at least one thing to restore.", MessageBoxImage.Warning); return; }
            var modules = _modules.Where(m => ids.Contains(m.Id)).ToList();
            bool safety = RestoreSafety.IsChecked == true;
            var backupFile = RestorePath.Text;

            // --- confirm ---
            var running = modules.Where(m => ProcessTools.Find(m.Processes).Count > 0).ToList();
            var overwrite = modules.Where(m => m.OverwritesSettings).ToList();
            var handBack = modules.Where(m => !m.OverwritesSettings).ToList();
            var lines = new List<string>();
            if (overwrite.Count > 0)
            {
                lines.Add("This replaces your current settings for:");
                lines.AddRange(overwrite.Select(m => "    - " + m.Name));
            }
            if (handBack.Count > 0)
            {
                if (lines.Count > 0) lines.Add("");
                lines.Add("These are put in \"Reformat Tool - Restored\" on your Desktop for you to use:");
                lines.AddRange(handBack.Select(m => "    - " + m.Name));
            }
            if (running.Count > 0)
            {
                lines.Add("");
                lines.Add("These apps will be closed, then started again afterwards: " + string.Join(", ", running.Select(m => m.Name)));
            }
            foreach (var m in modules.Where(m => !string.IsNullOrEmpty(m.RestoreWarning)))
            {
                lines.Add("");
                lines.Add(m.RestoreWarning);
            }
            if (overwrite.Count > 0)
            {
                lines.Add("");
                lines.Add(safety ? "Your current settings will be backed up first." : "No safety backup will be made, so this cannot be undone.");
            }
            lines.Add("");
            lines.Add("Continue?");
            if (Ask(string.Join("\n", lines), MessageBoxImage.Question, MessageBoxButton.YesNo) != MessageBoxResult.Yes) return;

            SetBusy(true);
            var restartIds = await CloseAppsAsync(running, "restore");
            if (restartIds == null) { SetBusy(false); StatusText.Text = "Restore cancelled"; return; }

            var stamp = DateTime.Now.ToString("yyyy-MM-dd_HHmmss");
            var safetyPath = safety ? Path.Combine(AppPaths.BackupsFolder, $"SafetyBackup_{Environment.MachineName}_{stamp}.zip") : null;
            var logFile = Path.Combine(AppPaths.LogsFolder, $"Restore_{stamp}.txt");

            AddLogLine("");
            AddLogLine($"Starting restore of {modules.Count} item(s)", LogLevel.Step);
            ProgressBar.Value = 0;

            RestoreResult result = null;
            Exception error = null;
            try
            {
                var engine = new ReformatEngine(new Reporter(_progress));
                result = await Task.Run(() => engine.Restore(modules, backupFile, safetyPath, restartIds, logFile));
            }
            catch (Exception ex) { error = ex; }
            finally { SetBusy(false); }

            if (error != null || result == null)
            {
                var message = error?.Message ?? "Unknown error.";
                AddLogLine(message, LogLevel.Error);
                StatusText.Text = "Restore failed";
                Ask("The restore failed:\n\n" + message, MessageBoxImage.Error);
                return;
            }

            StatusText.Text = "Restore complete";
            var text = "Restore complete!";
            if (result.Modules.Any(m => m.Status != ModuleStatus.Done))
                text += "\n\nSome items had problems or were skipped - check the activity log.";
            if (result.NextSteps.Count > 0)
                text += "\n\nStill to do (also listed in the activity log):\n\n" + string.Join("\n\n", result.NextSteps.Select(s => "- " + s));
            if (result.SafetyBackup != null)
                text += "\n\nYour previous settings were saved to:\n" + result.SafetyBackup;
            text += "\n\nIf something doesn't look right yet, sign out and back in (or restart).";
            Ask(text);
            if (Directory.Exists(AppPaths.RestoredFolder) && result.NextSteps.Count > 0) OpenInExplorer(AppPaths.RestoredFolder);
        }

        // =====================================================================
        //  Manual steps (pick the files you exported)
        // =====================================================================

        private void ManualBrowse_Click(object sender, RoutedEventArgs e)
        {
            if (!((sender as FrameworkElement)?.DataContext is ModuleItem item) || item.Module?.Manual == null) return;
            var manual = item.Module.Manual;
            var dialog = new OpenFileDialog { Title = $"Pick the file(s) for {item.Name}", Filter = manual.Filter, Multiselect = true };
            try
            {
                var folder = item.HasManualFiles ? Path.GetDirectoryName(item.ManualFiles[0]) : PathResolver.Expand(manual.StartFolder);
                if (folder != null && Directory.Exists(folder)) dialog.InitialDirectory = folder;
            }
            catch { }
            if (dialog.ShowDialog(this) != true) return;
            SetManualFiles(item, dialog.FileNames.ToList());
            item.IsChecked = true;
        }

        private void ManualClear_Click(object sender, RoutedEventArgs e)
        {
            if ((sender as FrameworkElement)?.DataContext is ModuleItem item) SetManualFiles(item, new List<string>());
        }

        private void SetManualFiles(ModuleItem item, List<string> files)
        {
            item.ManualFiles = files;
            _settings.ManualFiles[item.Id] = files;
            _settings.Save();
            ComputeSize(item);
        }

        // =====================================================================
        //  Small event handlers
        // =====================================================================

        private void BackupAll_Click(object sender, RoutedEventArgs e) { foreach (var i in _backupItems) i.IsChecked = true; }
        private void BackupNone_Click(object sender, RoutedEventArgs e) { foreach (var i in _backupItems) i.IsChecked = false; }
        private void RestoreAll_Click(object sender, RoutedEventArgs e) { foreach (var i in _restoreItems.Where(x => x.IsEnabled)) i.IsChecked = true; }
        private void RestoreNone_Click(object sender, RoutedEventArgs e) { foreach (var i in _restoreItems) i.IsChecked = false; }

        private void BackupPath_TextChanged(object sender, System.Windows.Controls.TextChangedEventArgs e)
        {
            if (!_settingPath) _backupPathIsCustom = true;
            UpdateDriveWarning();
        }

        private void BackupBrowse_Click(object sender, RoutedEventArgs e)
        {
            var current = BackupPath.Text.Trim();
            var dialog = new SaveFileDialog
            {
                Title = "Save backup as",
                Filter = "Backup zip (*.zip)|*.zip",
                DefaultExt = ".zip",
                FileName = current.Length > 0 ? Path.GetFileName(current) : Path.GetFileName(DefaultBackupPath()),
            };
            try
            {
                var folder = current.Length > 0 ? Path.GetDirectoryName(current) : AppPaths.BackupsFolder;
                if (Directory.Exists(folder)) dialog.InitialDirectory = folder;
            }
            catch { }
            if (dialog.ShowDialog(this) == true) SetBackupPath(dialog.FileName, custom: true);
        }

        private void RestoreBrowse_Click(object sender, RoutedEventArgs e)
        {
            var dialog = new OpenFileDialog { Title = "Choose a backup to restore", Filter = "Backup zip (*.zip)|*.zip" };
            try
            {
                var folder = RestorePath.Text.Length > 0 ? Path.GetDirectoryName(RestorePath.Text) : AppPaths.BackupsFolder;
                if (Directory.Exists(folder)) dialog.InitialDirectory = folder;
            }
            catch { }
            if (dialog.ShowDialog(this) == true) OpenRestoreFile(dialog.FileName);
        }

        private void OpenFolder_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                Directory.CreateDirectory(AppPaths.BackupsFolder);
                OpenInExplorer(AppPaths.BackupsFolder);
            }
            catch (Exception ex) { Ask("Couldn't open the backups folder: " + ex.Message, MessageBoxImage.Warning); }
        }

        private static string DroppedZip(DragEventArgs e) =>
            e.Data.GetData(DataFormats.FileDrop) is string[] files && files.Length == 1 &&
            files[0].EndsWith(".zip", StringComparison.OrdinalIgnoreCase) ? files[0] : null;

        private void Window_PreviewDragOver(object sender, DragEventArgs e)
        {
            e.Effects = !_busy && DroppedZip(e) != null ? DragDropEffects.Copy : DragDropEffects.None;
            e.Handled = true;
        }

        private void Window_PreviewDrop(object sender, DragEventArgs e)
        {
            var zip = DroppedZip(e);
            if (!_busy && zip != null)
            {
                TabRestore.IsChecked = true;
                OpenRestoreFile(zip);
            }
            e.Handled = true;
        }

        private void Window_Closing(object sender, CancelEventArgs e)
        {
            if (_busy && Ask("A backup or restore is still running. Closing now could leave things half done.\n\nClose anyway?",
                             MessageBoxImage.Warning, MessageBoxButton.YesNo) != MessageBoxResult.Yes)
                e.Cancel = true;
        }

        // =====================================================================
        //  Window chrome
        // =====================================================================

        [DllImport("dwmapi.dll")]
        private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref int value, int size);

        private void Window_SourceInitialized(object sender, EventArgs e)
        {
            try
            {
                var hwnd = new WindowInteropHelper(this).Handle;
                int dark = 1;
                DwmSetWindowAttribute(hwnd, 20, ref dark, sizeof(int));       // dark title bar
                int caption = 0x001B1717;                                     // #17171B as 0x00BBGGRR
                DwmSetWindowAttribute(hwnd, 35, ref caption, sizeof(int));    // caption colour (Windows 11)
            }
            catch { }
        }

        /// <summary>--screenshot: save the window as a PNG, then close (used for testing).</summary>
        private void Window_ContentRendered(object sender, EventArgs e)
        {
            if (string.IsNullOrEmpty(_options.Screenshot)) return;
            // wait (up to 20s) for the sizes to be worked out, so the picture shows them
            var started = DateTime.Now;
            var wait = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(250) };
            wait.Tick += (s, a) =>
            {
                if (_backupItems.Any(i => i.SizeBytes == null) && (DateTime.Now - started).TotalSeconds < 20) return;
                wait.Stop();
                SaveScreenshot();
            };
            wait.Start();
        }

        private void SaveScreenshot()
        {
            Dispatcher.BeginInvoke(new Action(() =>
            {
                var margin = Root.Margin;
                int width = (int)(Root.ActualWidth + margin.Left + margin.Right);
                int height = (int)(Root.ActualHeight + margin.Top + margin.Bottom);
                var visual = new DrawingVisual();
                using (var dc = visual.RenderOpen())
                {
                    dc.DrawRectangle(Background, null, new Rect(0, 0, width, height));
                    dc.DrawRectangle(new VisualBrush(Root), null, new Rect(margin.Left, margin.Top, Root.ActualWidth, Root.ActualHeight));
                }
                var bitmap = new RenderTargetBitmap(width, height, 96, 96, PixelFormats.Pbgra32);
                bitmap.Render(visual);
                var encoder = new PngBitmapEncoder();
                encoder.Frames.Add(BitmapFrame.Create(bitmap));
                using (var stream = File.Create(_options.Screenshot)) encoder.Save(stream);
                Close();
            }), DispatcherPriority.ApplicationIdle);
        }
    }
}
