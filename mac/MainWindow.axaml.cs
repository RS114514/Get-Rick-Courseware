using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.Threading.Tasks;

namespace USBAutoCopy
{
    /// <summary>历史列表行数据模型（供 ListView 绑定）。</summary>
    public class HistoryRow
    {
        public string FormattedTime { get; set; }
        public string DeviceDisplay { get; set; }
        public string FileCountText { get; set; }
        public string Status { get; set; }
        public string StatusColor { get; set; }
        public string TargetFolder { get; set; }
        public BackupRecord Record { get; set; }
    }

    public partial class MainWindow : Window
    {
        private App _appContext;
        private System.Threading.Timer _driveRefreshTimer;
        private Dictionary<string, string> _driveMap = new Dictionary<string, string>(); // 显示文本 -> 唯一标识
        private ObservableCollection<string> _logEntries = new ObservableCollection<string>();
        private ObservableCollection<HistoryRow> _historyRows = new ObservableCollection<HistoryRow>();
        private bool _isExplicitClose = false;
        private HashSet<string> _lastVolumes = new HashSet<string>();
        private readonly object _refreshLock = new object();
        private bool _isRefreshing = false;

        // 动画状态
        private bool _viewAnimating = false;
        private bool _monitorTabActive = true;

        public MainWindow()
        {
            InitializeComponent();
        }

        public MainWindow(App context)
        {
            _appContext = context;
            InitializeComponent();

            LstLog.ItemsSource = _logEntries;
            LvHistory.ItemsSource = _historyRows;
            LvHistory.DoubleTapped += LvHistory_DoubleTapped;

            // 入场动画：淡入
            Opacity = 0;
            Opacity = 1;

            LoadSettings();
            LoadAutoStartStatus();
            RefreshHistoryView();

            // 定期刷新 U 盘列表（后台线程）
            _driveRefreshTimer = new System.Threading.Timer(_ =>
            {
                RefreshDriveList(force: false);
            }, null, 0, 2000);

            // 订阅备份历史变更
            BackupHistoryManager.OnHistoryChanged += () =>
            {
                Dispatcher.UIThread.Post(RefreshHistoryView);
            };

            Closing += MainWindow_Closing;
        }

        // ==================== 选项卡切换 ====================

        private void TabMonitor_Click(object sender, RoutedEventArgs e)
        {
            if (_monitorTabActive) return;
            _monitorTabActive = true;
            AnimateTabSwitch(showMonitor: true);
        }

        private void TabHistory_Click(object sender, RoutedEventArgs e)
        {
            if (!_monitorTabActive) return;
            _monitorTabActive = false;
            RefreshHistoryView();
            AnimateTabSwitch(showMonitor: false);
        }

        /// <summary>带淡入的视图切换：先隐藏旧视图，再淡入新视图。</summary>
        private void AnimateTabSwitch(bool showMonitor)
        {
            if (_viewAnimating) return;
            _viewAnimating = true;

            UpdateTabVisuals();

            var outPanel = showMonitor ? HistoryView : (Panel)MonitorView;
            var inPanel = showMonitor ? MonitorView : HistoryView;

            outPanel.IsVisible = false;
            outPanel.Opacity = 0;

            inPanel.IsVisible = true;
            inPanel.Opacity = 0;

            // 淡入动画：用 DispatcherTimer 逐帧提升透明度（跨版本最稳）
            var animTimer = new Avalonia.Threading.DispatcherTimer
            {
                Interval = TimeSpan.FromMilliseconds(16)
            };
            double progress = 0;
            animTimer.Tick += (s, e) =>
            {
                progress += 0.09;
                if (progress >= 1.0)
                {
                    progress = 1.0;
                    animTimer.Stop();
                    inPanel.Opacity = 1;
                    _viewAnimating = false;
                    return;
                }
                inPanel.Opacity = progress;
            };
            animTimer.Start();
        }

        private void UpdateTabVisuals()
        {
            TabMonitor.Classes.Set("active", _monitorTabActive);
            TabHistory.Classes.Set("active", !_monitorTabActive);
        }

        // ==================== 设置 ====================

        private void LoadSettings()
        {
            string savedPath = Properties.Settings.Default.BackupPath;
            if (!string.IsNullOrEmpty(savedPath))
            {
                TxtBackupPath.Text = savedPath;
            }

            // 回填「仅备份09上课」选项
            ChkCoursewareOnly.IsChecked = Properties.Settings.Default.CoursewareOnly;
        }

        private void LoadAutoStartStatus()
        {
            ChkAutoStart.IsChecked = _appContext.GetAutoStartStatus();
        }

        public void UpdateAutoStartCheckbox(bool isChecked)
        {
            ChkAutoStart.IsChecked = isChecked;
        }

        private async void BtnBrowse_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                var folders = await StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions
                {
                    Title = "选择课件保存文件夹",
                    AllowMultiple = false
                });

                if (folders != null && folders.Count > 0)
                {
                    string selectedPath = folders[0].Path.LocalPath;
                    TxtBackupPath.Text = selectedPath;
                    Properties.Settings.Default.BackupPath = selectedPath;
                    Properties.Settings.Save();
                    AddLog($"📁 设置保存路径: {selectedPath}");
                }
            }
            catch (Exception ex)
            {
                await ShowMessageBox("错误", $"无法选择文件夹: {ex.Message}");
            }
        }

        private async void BtnStart_Click(object sender, RoutedEventArgs e)
        {
            if (string.IsNullOrEmpty(TxtBackupPath.Text))
            {
                await ShowMessageBox("提示", "请先选择课件保存文件夹！");
                return;
            }

            if (!Directory.Exists(TxtBackupPath.Text))
            {
                try
                {
                    Directory.CreateDirectory(TxtBackupPath.Text);
                    AddLog($"📁 创建保存目录: {TxtBackupPath.Text}");
                }
                catch (Exception ex)
                {
                    await ShowMessageBox("错误", $"无法创建保存目录: {ex.Message}");
                    return;
                }
            }

            _appContext.StartMonitoring();
        }

        private void BtnStop_Click(object sender, RoutedEventArgs e)
        {
            _appContext.StopMonitoring();
        }

        private void BtnExitApp_Click(object sender, RoutedEventArgs e)
        {
            _appContext.Exit();
        }

        private void BtnClearLog_Click(object sender, RoutedEventArgs e)
        {
            _logEntries.Clear();
            AddLog("日志已清空");
        }

        private void BtnOpenLogs_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                string logsDir = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "logs");
                Directory.CreateDirectory(logsDir);
                OpenFolder(logsDir);
            }
            catch { }
        }

        private static void OpenFolder(string path)
        {
            try
            {
                if (Directory.Exists(path))
                    System.Diagnostics.Process.Start("open", $"\"{path}\"");
            }
            catch { }
        }

        public string GetBackupPath()
        {
            return TxtBackupPath.Text;
        }

        public void AddLog(string message)
        {
            Dispatcher.UIThread.Post(() =>
            {
                string time = DateTime.Now.ToString("HH:mm:ss");
                string entry = $"[{time}] {message}";
                _logEntries.Insert(0, entry);
                if (_logEntries.Count > 500)
                    _logEntries.RemoveAt(_logEntries.Count - 1);

                try
                {
                    string exeDir = AppDomain.CurrentDomain.BaseDirectory;
                    string logsDir = Path.Combine(exeDir, "logs");
                    Directory.CreateDirectory(logsDir);
                    string logFile = Path.Combine(logsDir, $"{DateTime.Now:yyyyMMdd}.log");
                    File.AppendAllText(logFile, $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] {message}{Environment.NewLine}");
                }
                catch { }
            });
        }

        public void SetMonitoringStatus(bool isMonitoring)
        {
            Dispatcher.UIThread.Post(() =>
            {
                BtnStart.IsEnabled = !isMonitoring;
                BtnStop.IsEnabled = isMonitoring;
                TxtStatus.Text = isMonitoring ? "正在实时监控" : "监控已停止";
                StatusDot.Fill = isMonitoring
                    ? Avalonia.Media.Brushes.White
                    : Avalonia.Media.Brushes.White;
                if (StatusBadge.Classes.Contains("on") != isMonitoring)
                {
                    StatusBadge.Classes.Set("on", isMonitoring);
                    StatusBadge.Classes.Set("off", !isMonitoring);
                }
                TxtStatus.Foreground = isMonitoring
                    ? new SolidColorBrush(Color.Parse("#03543F"))
                    : new SolidColorBrush(Color.Parse("#64748B"));
                StatusDot.Fill = isMonitoring
                    ? new SolidColorBrush(Color.Parse("#10B981"))
                    : new SolidColorBrush(Color.Parse("#94A3B8"));
            });
        }

        // ==================== U 盘列表 ====================

        private void RefreshDriveList(bool force = false)
        {
            lock (_refreshLock)
            {
                if (_isRefreshing) return;
                _isRefreshing = true;
            }

            Task.Run(() =>
            {
                try
                {
                    var currentVolumes = new HashSet<string>();
                    if (Directory.Exists("/Volumes"))
                    {
                        foreach (var dir in Directory.GetDirectories("/Volumes"))
                        {
                            currentVolumes.Add(dir);
                        }
                    }

                    bool changed = false;
                    lock (_refreshLock)
                    {
                        if (currentVolumes.Count != _lastVolumes.Count)
                        {
                            changed = true;
                        }
                        else
                        {
                            foreach (var vol in currentVolumes)
                            {
                                if (!_lastVolumes.Contains(vol))
                                {
                                    changed = true;
                                    break;
                                }
                            }
                        }
                    }

                    if (!force && !changed && _driveMap.Count > 0)
                    {
                        return;
                    }

                    var blocked = Properties.Settings.Default.GetBlockedList();
                    var newDriveMap = new Dictionary<string, string>();

                    foreach (var dir in currentVolumes)
                    {
                        if (USBMonitor.IsMacUsbDrive(dir))
                        {
                            string drivePath = dir;
                            string label = Path.GetFileName(dir);
                            string uniqueId = USBMonitor.GetDriveUniqueId(drivePath);
                            bool isBlocked = blocked.Contains(uniqueId);
                            string display = isBlocked ? $"{drivePath} - {label} [已屏蔽]" : $"{drivePath} - {label}";
                            newDriveMap[display] = uniqueId;
                        }
                    }

                    Dispatcher.UIThread.Post(() =>
                    {
                        lock (_refreshLock)
                        {
                            _driveMap = newDriveMap;
                            _lastVolumes = currentVolumes;
                        }

                        string selected = CmbDrives.SelectedItem as string;
                        CmbDrives.Items.Clear();
                        if (newDriveMap.Count == 0)
                        {
                            CmbDrives.Items.Add("（无可移动设备）");
                        }
                        else
                        {
                            foreach (var key in newDriveMap.Keys)
                            {
                                CmbDrives.Items.Add(key);
                            }
                        }

                        if (selected != null && CmbDrives.Items.Contains(selected))
                            CmbDrives.SelectedItem = selected;
                        else if (CmbDrives.Items.Count > 0)
                            CmbDrives.SelectedIndex = 0;
                    });
                }
                catch { }
                finally
                {
                    lock (_refreshLock)
                    {
                        _isRefreshing = false;
                    }
                }
            });
        }

        private async void BtnBlockDrive_Click(object sender, RoutedEventArgs e)
        {
            string display = CmbDrives.SelectedItem as string;
            if (string.IsNullOrEmpty(display) || display == "（无可移动设备）") return;

            if (!_driveMap.TryGetValue(display, out string uniqueId)) return;

            string friendlyName = display.Replace(" [已屏蔽]", "").Trim();

            var blocked = Properties.Settings.Default.GetBlockedList();
            if (blocked.Contains(uniqueId))
            {
                await ShowMessageBox("提示", $"「{friendlyName}」已在屏蔽列表中。");
                return;
            }

            Properties.Settings.Default.AddBlocked(uniqueId);
            AddLog($"🚫 已屏蔽 U 盘: {friendlyName}");
            RefreshDriveList(force: true);
        }

        private async void BtnManageBlock_Click(object sender, RoutedEventArgs e)
        {
            var dialog = new BlocklistWindow();
            await dialog.ShowDialog(this);
            RefreshDriveList(force: true);
        }

        private void ChkAutoStart_Click(object sender, RoutedEventArgs e)
        {
            bool isChecked = ChkAutoStart.IsChecked ?? false;
            _appContext.SetAutoStart(isChecked);
        }

        private void ChkCoursewareOnly_Click(object sender, RoutedEventArgs e)
        {
            // 持久化到 RickConfig.ini；USBMonitor 在每次处理 U 盘时读取，
            // 下次插入 U 盘即按新范围备份，无需重启监控
            Properties.Settings.Default.CoursewareOnly = ChkCoursewareOnly.IsChecked ?? false;
        }

        // ==================== 备份历史 ====================

        public void RefreshHistoryView()
        {
            try
            {
                var records = BackupHistoryManager.LoadHistory();
                _historyRows.Clear();

                int successCount = 0, cachedCount = 0, syncedCount = 0;
                foreach (var r in records)
                {
                    string statusColor = "#1E293B";
                    if (string.Equals(r.Status, "成功", StringComparison.OrdinalIgnoreCase))
                    {
                        statusColor = "#059669";
                        successCount++;
                    }
                    else if (string.Equals(r.Status, "本地暂存", StringComparison.OrdinalIgnoreCase))
                    {
                        statusColor = "#D97706";
                        cachedCount++;
                    }
                    else if (string.Equals(r.Status, "已同步", StringComparison.OrdinalIgnoreCase))
                    {
                        statusColor = "#2563EB";
                        syncedCount++;
                    }
                    else if (string.Equals(r.Status, "失败", StringComparison.OrdinalIgnoreCase))
                    {
                        statusColor = "#DC2626";
                    }

                    _historyRows.Add(new HistoryRow
                    {
                        FormattedTime = r.FormattedTime,
                        DeviceDisplay = r.DeviceDisplay,
                        FileCountText = $"{r.FileCount} 个文件",
                        Status = r.Status,
                        StatusColor = statusColor,
                        TargetFolder = r.TargetFolder,
                        Record = r
                    });
                }

                TxtHistorySummary.Text = $"累计备份 {records.Count} 次 · 成功 {successCount} · 本地暂存 {cachedCount} · 已同步 {syncedCount}";
                TabHistory.Content = $"📋 备份历史 ({records.Count})";
            }
            catch { }
        }

        private void LvHistory_DoubleTapped(object sender, Avalonia.Input.TappedEventArgs e)
        {
            if (LvHistory.SelectedItem is HistoryRow row && row.Record != null)
            {
                OpenHistoryFolder(row.Record);
            }
        }

        private void BtnOpenHistoryFolder_Click(object sender, RoutedEventArgs e)
        {
            if (LvHistory.SelectedItem is HistoryRow row && row.Record != null)
            {
                OpenHistoryFolder(row.Record);
            }
        }

        private static void OpenHistoryFolder(BackupRecord record)
        {
            try
            {
                if (!string.IsNullOrEmpty(record.TargetFolder) && Directory.Exists(record.TargetFolder))
                {
                    System.Diagnostics.Process.Start("open", $"\"{record.TargetFolder}\"");
                }
            }
            catch { }
        }

        private void BtnRefreshHistory_Click(object sender, RoutedEventArgs e)
        {
            RefreshHistoryView();
        }

        private async void BtnClearHistory_Click(object sender, RoutedEventArgs e)
        {
            bool ok = await MessageBoxWindow.ShowConfirm(this,
                "清空历史确认",
                "确定要清空所有课件备份历史记录吗？\n（注：这不会删除磁盘中已备份的课件文件）");
            if (ok)
            {
                BackupHistoryManager.ClearHistory();
                RefreshHistoryView();
            }
        }

        // ==================== 窗口 ====================

        private void MainWindow_Closing(object sender, WindowClosingEventArgs e)
        {
            if (!_isExplicitClose)
            {
                e.Cancel = true;
                Hide();
                AddLog("程序已最小化到托盘，单击托盘图标可重新打开");
            }
        }

        public void CloseExplicitly()
        {
            _isExplicitClose = true;
            Close();
        }

        private Task ShowMessageBox(string title, string text)
        {
            return MessageBoxWindow.Show(this, title, text);
        }
    }
}