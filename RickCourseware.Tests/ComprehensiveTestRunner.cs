using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Threading;
using System.Windows.Forms;
using USBAutoCopy;
using USBAutoCopy.Properties;

namespace RickCourseware.Tests
{
    public static class ComprehensiveTestRunner
    {
        private static int passed = 0;
        private static int failed = 0;

        private static void Assert(bool condition, string message)
        {
            if (!condition)
            {
                throw new Exception("Assertion Failed: " + message);
            }
        }

        private static void AssertEqual<T>(T expected, T actual, string message = "")
        {
            if (!EqualityComparer<T>.Default.Equals(expected, actual))
            {
                throw new Exception($"Assertion Failed: Expected [{expected}], but got [{actual}]. {message}");
            }
        }

        private static void RunTest(string testName, Action testAction)
        {
            try
            {
                testAction();
                passed++;
                Console.WriteLine($"[PASS] {testName}");
            }
            catch (Exception ex)
            {
                failed++;
                Console.WriteLine($"[FAIL] {testName}: {ex.Message}");
            }
        }

        public static int Main()
        {
            Console.WriteLine("========================================");
            Console.WriteLine("  Rick Courseware 综合自动化测试套件  ");
            Console.WriteLine("========================================");

            // 1. SanitizeFolderNameTests
            RunTest("SanitizeFolderName_NormalAndEdgeCases", () =>
            {
                AssertEqual("未命名", USBMonitor.SanitizeFolderName(null));
                AssertEqual("未命名", USBMonitor.SanitizeFolderName(""));
                AssertEqual("未命名", USBMonitor.SanitizeFolderName("   "));
                AssertEqual("正常名称", USBMonitor.SanitizeFolderName("正常名称"));
                AssertEqual("名称 带有 空格", USBMonitor.SanitizeFolderName("名称 带有 空格"));
                AssertEqual("带有非法字符_________", USBMonitor.SanitizeFolderName("带有非法字符\\/:*?\"<>|"));
                AssertEqual("超长文件名1234567890123456789012345", USBMonitor.SanitizeFolderName("超长文件名123456789012345678901234567890这部分应该被截断"));
                AssertEqual("超长文件名且截断后末尾是空格", USBMonitor.SanitizeFolderName("超长文件名且截断后末尾是空格                  "));
                AssertEqual("首尾带空格名称", USBMonitor.SanitizeFolderName("   首尾带空格名称   "));
                AssertEqual("a_b_c_d", USBMonitor.SanitizeFolderName("a:b\\c/d"));
            });

            // 2. SettingsTests
            RunTest("Settings_BackupPathAndAutoStart", () =>
            {
                string testPath = @"Z:\春晖课件\高一12班";
                Settings.Default.BackupPath = testPath;
                AssertEqual(testPath, Settings.Default.BackupPath);

                Settings.Default.AutoStart = true;
                AssertEqual(true, Settings.Default.AutoStart);
                Settings.Default.AutoStart = false;
                AssertEqual(false, Settings.Default.AutoStart);

                Settings.Default.BlockedDrives = "";
                AssertEqual(0, Settings.Default.GetBlockedList().Count);
                Settings.Default.AddBlocked("U_Disk_1");
                Settings.Default.AddBlocked("U_Disk_2");
                AssertEqual(2, Settings.Default.GetBlockedList().Count);
                Assert(Settings.Default.GetBlockedList().Contains("U_Disk_1"), "Contains U_Disk_1");
                Settings.Default.RemoveBlocked("U_Disk_1");
                AssertEqual(1, Settings.Default.GetBlockedList().Count);
                Assert(!Settings.Default.GetBlockedList().Contains("U_Disk_1"), "Removed U_Disk_1");
            });

            // 3. USBMonitorTests (startup drive ignore + insertion detection)
            RunTest("USBMonitor_IgnoreInitialDrivesAndDetectNew", () =>
            {
                var processedDrives = new List<string>();
                var logs = new List<string>();
                var drives = new HashSet<string> { "/dev/driveD" };

                var monitor = new USBMonitor("/tmp/backup_test", (msg) => logs.Add(msg));
                monitor.GetDrivesFunc = () =>
                {
                    lock (drives) { return new HashSet<string>(drives); }
                };
                monitor.ProcessUSBAction = (drive) =>
                {
                    lock (processedDrives) { processedDrives.Add(drive); }
                };

                monitor.Start();
                Thread.Sleep(500);

                lock (processedDrives)
                {
                    AssertEqual(0, processedDrives.Count, "Initial drive should be ignored");
                }

                lock (drives) { drives.Add("/dev/driveE"); }
                Thread.Sleep(2500);

                lock (processedDrives)
                {
                    AssertEqual(1, processedDrives.Count, "New drive should be processed");
                    Assert(processedDrives.Contains("/dev/driveE"), "Processed drive E");
                    Assert(!processedDrives.Contains("/dev/driveD"), "Did not process drive D");
                }

                monitor.Stop();
            });

            // 4. Test Local Cache Directory creation
            RunTest("USBMonitor_LocalCacheDirectoryValid", () =>
            {
                string cacheDir = USBMonitor.GetLocalCacheDirectory();
                Assert(!string.IsNullOrEmpty(cacheDir), "Cache directory should not be empty");
                Assert(Directory.Exists(cacheDir), "Cache directory should exist on disk");
            });

            // 5. Test Path Reachability & Offline Detection
            RunTest("USBMonitor_PathReachability", () =>
            {
                string validDir = Path.Combine(Path.GetTempPath(), "RickReachableTest_" + Guid.NewGuid().ToString("N"));
                Directory.CreateDirectory(validDir);
                try
                {
                    Assert(USBMonitor.IsPathReachable(validDir), "Existing directory should be reachable");
                    
                    string validSubDir = Path.Combine(validDir, "Sub1", "Sub2");
                    Assert(USBMonitor.IsPathReachable(validSubDir), "Subdirectory under reachable root should be reachable");

                    string unreachablePath = @"Q:\NonExistentDrive\RickFolder";
                    Assert(!USBMonitor.IsPathReachable(unreachablePath), "Non-existent drive root should not be reachable");
                }
                finally
                {
                    if (Directory.Exists(validDir)) Directory.Delete(validDir, true);
                }
            });

            // 6. Test Local Cache & Offline USB Copy + Notification Text
            RunTest("USBMonitor_OfflineLocalCachingAndNotification", () =>
            {
                string offlineTarget = @"X:\UnreachableNas\Courseware";
                var logs = new List<string>();
                string notifiedTitle = null;
                string notifiedMessage = null;

                var monitor = new USBMonitor(offlineTarget, (msg) => logs.Add(msg), (title, msg) =>
                {
                    notifiedTitle = title;
                    notifiedMessage = msg;
                });

                // 创建模拟 U 盘目录和文件
                string fakeUsbDir = Path.Combine(Path.GetTempPath(), "FakeUSB_" + Guid.NewGuid().ToString("N"));
                Directory.CreateDirectory(fakeUsbDir);
                string testFile = Path.Combine(fakeUsbDir, "课件第一讲.pptx");
                File.WriteAllText(testFile, "课件演示数据");

                try
                {
                    // 调用私有/内部 ProcessUSBAction
                    monitor.ProcessUSBAction(fakeUsbDir);

                    // 验证通知内容完全一致
                    AssertEqual("获取Rick课件", notifiedTitle, "Notification title matches");
                    AssertEqual("云上春晖未连接，课件已暂存本地，等待网络恢复自动同步", notifiedMessage, "Notification message matches exactly");

                    // 验证课件确已暂存到 LocalCache
                    string cacheDir = USBMonitor.GetLocalCacheDirectory();
                    string[] subDirs = Directory.GetDirectories(cacheDir);
                    Assert(subDirs.Length > 0, "Local cache should contain cached courseware folder");

                    // 验证文件内容在缓存中完整
                    bool foundFile = false;
                    foreach (var sdir in subDirs)
                    {
                        string target = Path.Combine(sdir, "课件第一讲.pptx");
                        if (File.Exists(target))
                        {
                            foundFile = true;
                            AssertEqual("课件演示数据", File.ReadAllText(target), "Cached file content matches");
                            break;
                        }
                    }
                    Assert(foundFile, "Target file should exist inside local cache");
                }
                finally
                {
                    if (Directory.Exists(fakeUsbDir)) Directory.Delete(fakeUsbDir, true);
                }
            });

            // 7. Test Background Sync from Local Cache to NAS when reachable
            RunTest("USBMonitor_SyncLocalCacheToNas", () =>
            {
                string fakeNasDir = Path.Combine(Path.GetTempPath(), "FakeNas_" + Guid.NewGuid().ToString("N"));
                Directory.CreateDirectory(fakeNasDir);

                string notifiedTitle = null;
                string notifiedMessage = null;
                var logs = new List<string>();

                var monitor = new USBMonitor(fakeNasDir, (msg) => logs.Add(msg), (title, msg) =>
                {
                    notifiedTitle = title;
                    notifiedMessage = msg;
                });

                // 确保存储目录有缓存
                string cacheDir = USBMonitor.GetLocalCacheDirectory();
                string testBatchFolder = Path.Combine(cacheDir, "20260918_SyncTest_Folder");
                if (!Directory.Exists(testBatchFolder)) Directory.CreateDirectory(testBatchFolder);
                File.WriteAllText(Path.Combine(testBatchFolder, "同步测试课件.pdf"), "PDF内容12345");

                try
                {
                    int synced = monitor.SyncLocalCacheToNas(fakeNasDir);
                    Assert(synced > 0, "Should have synced at least 1 folder");

                    // 验证已迁移至 NAS 目录
                    string migratedFile = Path.Combine(fakeNasDir, "20260918_SyncTest_Folder", "同步测试课件.pdf");
                    Assert(File.Exists(migratedFile), "File should be migrated to fake NAS");
                    AssertEqual("PDF内容12345", File.ReadAllText(migratedFile), "Migrated file content intact");

                    // 验证本地暂存目录对应批次已被清理
                    Assert(!Directory.Exists(testBatchFolder), "Local cache folder should have been deleted after migration");

                    // 验证发出恢复同步成功的托盘通知
                    AssertEqual("获取Rick课件", notifiedTitle, "Sync notification title");
                    Assert(notifiedMessage != null && notifiedMessage.Contains("云上春晖已连接，本地暂存课件已成功同步至网络盘"), "Sync notification message");
                }
                finally
                {
                    if (Directory.Exists(fakeNasDir)) Directory.Delete(fakeNasDir, true);
                    if (Directory.Exists(testBatchFolder)) Directory.Delete(testBatchFolder, true);
                }
            });

            // 8. Test DpiScaler Scaling Math (100%, 200%, 300%)
            RunTest("DpiScaler_ProportionalScalingVerification", () =>
            {
                var baseFormSize = new Size(680, 630);
                var lblBounds = new Rectangle(20, 20, 120, 25);
                float lblFontSize = 10f;
                var txtBounds = new Rectangle(150, 18, 400, 25);
                float txtFontSize = 9f;

                // 测试 200% DPI (4K 屏幕常见比例)
                float scale200 = 2.0f;
                var formSize200 = DpiScaler.CalculateScaledSize(baseFormSize, scale200);
                var lblBounds200 = DpiScaler.CalculateScaledBounds(lblBounds, scale200);
                float lblFont200 = DpiScaler.CalculateScaledFontSize(lblFontSize, scale200);
                var txtBounds200 = DpiScaler.CalculateScaledBounds(txtBounds, scale200);
                float txtFont200 = DpiScaler.CalculateScaledFontSize(txtFontSize, scale200);

                AssertEqual(1360, formSize200.Width, "200% ClientSize Width");
                AssertEqual(1260, formSize200.Height, "200% ClientSize Height");
                AssertEqual(40, lblBounds200.Left, "200% Label Left");
                AssertEqual(40, lblBounds200.Top, "200% Label Top");
                AssertEqual(240, lblBounds200.Width, "200% Label Width");
                AssertEqual(50, lblBounds200.Height, "200% Label Height");
                AssertEqual(20f, lblFont200, "200% Label Font Size");

                AssertEqual(300, txtBounds200.Left, "200% TextBox Left");
                AssertEqual(36, txtBounds200.Top, "200% TextBox Top");
                AssertEqual(800, txtBounds200.Width, "200% TextBox Width");
                AssertEqual(50, txtBounds200.Height, "200% TextBox Height");
                AssertEqual(18f, txtFont200, "200% TextBox Font Size");

                // 测试 300% DPI (4K 教学一体机超高缩放比例)
                float scale300 = 3.0f;
                var formSize300 = DpiScaler.CalculateScaledSize(baseFormSize, scale300);
                var lblBounds300 = DpiScaler.CalculateScaledBounds(lblBounds, scale300);
                float lblFont300 = DpiScaler.CalculateScaledFontSize(lblFontSize, scale300);
                var txtBounds300 = DpiScaler.CalculateScaledBounds(txtBounds, scale300);
                float txtFont300 = DpiScaler.CalculateScaledFontSize(txtFontSize, scale300);

                AssertEqual(2040, formSize300.Width, "300% ClientSize Width");
                AssertEqual(1890, formSize300.Height, "300% ClientSize Height");
                AssertEqual(60, lblBounds300.Left, "300% Label Left");
                AssertEqual(60, lblBounds300.Top, "300% Label Top");
                AssertEqual(360, lblBounds300.Width, "300% Label Width");
                AssertEqual(75, lblBounds300.Height, "300% Label Height");
                AssertEqual(30f, lblFont300, "300% Label Font Size");

                AssertEqual(450, txtBounds300.Left, "300% TextBox Left");
                AssertEqual(54, txtBounds300.Top, "300% TextBox Top");
                AssertEqual(1200, txtBounds300.Width, "300% TextBox Width");
                AssertEqual(75, txtBounds300.Height, "300% TextBox Height");
                AssertEqual(27f, txtFont300, "300% TextBox Font Size");

                // 还原 100%
                float scale100 = 1.0f;
                var formSize100 = DpiScaler.CalculateScaledSize(baseFormSize, scale100);
                var lblBounds100 = DpiScaler.CalculateScaledBounds(lblBounds, scale100);
                float lblFont100 = DpiScaler.CalculateScaledFontSize(lblFontSize, scale100);

                AssertEqual(680, formSize100.Width, "100% ClientSize Width");
                AssertEqual(630, formSize100.Height, "100% ClientSize Height");
                AssertEqual(20, lblBounds100.Left, "100% Label Left");
                AssertEqual(20, lblBounds100.Top, "100% Label Top");
                AssertEqual(120, lblBounds100.Width, "100% Label Width");
                AssertEqual(25, lblBounds100.Height, "100% Label Height");
                AssertEqual(10f, lblFont100, "100% Label Font Size");
            });

            // 9. Test Preservation of Offline NAS Path in Settings
            RunTest("Settings_OfflineNasPathPreserved", () =>
            {
                string offlineNasPath = @"Z:\春晖云盘\高一12班课件";
                Settings.Default.BackupPath = offlineNasPath;
                Settings.Save();

                // 验证设置不依赖该路径当前是否存在
                Assert(!Directory.Exists(offlineNasPath), "Network drive is offline/non-existent");
                AssertEqual(offlineNasPath, Settings.Default.BackupPath, "Backup path must be preserved exactly");
            });

            // 10. Test DpiScaler FormFont and Dynamic Shrink (200% down to 100%)
            RunTest("DpiScaler_FormFontAndDynamicShrink", () =>
            {
                var baseFormSize = new Size(680, 630);
                float baseFontSize = 9f;

                // 放大至 200%
                var size200 = DpiScaler.CalculateScaledSize(baseFormSize, 2.0f);
                float font200 = DpiScaler.CalculateScaledFontSize(baseFontSize, 2.0f);
                AssertEqual(1360, size200.Width, "200% Width");
                AssertEqual(1260, size200.Height, "200% Height");
                AssertEqual(18f, font200, "200% Form Font Size");

                // 缩小回 100% (验证缩小算法)
                var size100 = DpiScaler.CalculateScaledSize(baseFormSize, 1.0f);
                float font100 = DpiScaler.CalculateScaledFontSize(baseFontSize, 1.0f);
                AssertEqual(680, size100.Width, "100% Width after downscale");
                AssertEqual(630, size100.Height, "100% Height after downscale");
                AssertEqual(9f, font100, "100% Form Font Size restored");
            });

            // 11. Test HasAnyCachedCourseware and Sync Bypass when empty
            RunTest("USBMonitor_HasAnyCachedCourseware_And_EmptySyncBypass", () =>
            {
                // 清理所有测试可能残留的暂存
                var roots = USBMonitor.GetAllPossibleCacheDirectories();
                foreach (var r in roots)
                {
                    if (Directory.Exists(r))
                    {
                        foreach (var d in Directory.GetDirectories(r))
                        {
                            try { Directory.Delete(d, true); } catch { }
                        }
                    }
                }

                Assert(!USBMonitor.HasAnyCachedCourseware(), "No cached courseware initially");

                var monitor = new USBMonitor(@"\\non-existent-server\share", null, null);
                // 当没有暂存时，SyncLocalCacheToNas 应当立即返回 0 且不探测网络
                int synced = monitor.SyncLocalCacheToNas(@"\\non-existent-server\share");
                AssertEqual(0, synced, "Should return 0 when no cache to sync");
            });

            // 12. Test Exactly Single Notification on Offline USB Insertion (No Duplicates)
            RunTest("USBMonitor_SingleNotificationDelivery_NoDuplicates", () =>
            {
                int notifyCount = 0;
                string lastTitle = null;
                string lastMessage = null;

                var monitor = new USBMonitor(@"X:\OfflineServer\Target", null, (t, m) =>
                {
                    notifyCount++;
                    lastTitle = t;
                    lastMessage = m;
                });

                string fakeUsb = Path.Combine(Path.GetTempPath(), "FakeUSB_SingleNotify_" + Guid.NewGuid().ToString("N"));
                Directory.CreateDirectory(fakeUsb);
                File.WriteAllText(Path.Combine(fakeUsb, "课件.pptx"), "内容");

                try
                {
                    monitor.ProcessUSBAction(fakeUsb);

                    AssertEqual(1, notifyCount, "Exactly ONE notification should be delivered for offline insertion");
                    AssertEqual("获取Rick课件", lastTitle, "Notification title matches");
                    AssertEqual("云上春晖未连接，课件已暂存本地，等待网络恢复自动同步", lastMessage, "Exact offline notification message");
                }
                finally
                {
                    if (Directory.Exists(fakeUsb)) Directory.Delete(fakeUsb, true);
                    // 清理暂存
                    string cacheDir = USBMonitor.GetLocalCacheDirectory();
                    foreach (var d in Directory.GetDirectories(cacheDir))
                    {
                        try { Directory.Delete(d, true); } catch { }
                    }
                }
            });

            // 13. Test DpiScaler Fractional 4K Scaling and Boundary Conditions
            RunTest("DpiScaler_Fractional4KScalingAndBoundaries", () =>
            {
                var baseSize = new Size(680, 630);
                // 250% scale (4K 典型缩放)
                var size250 = DpiScaler.CalculateScaledSize(baseSize, 2.5f);
                AssertEqual(1700, size250.Width, "250% Width");
                AssertEqual(1575, size250.Height, "250% Height");

                // 150% scale
                var size150 = DpiScaler.CalculateScaledSize(baseSize, 1.5f);
                AssertEqual(1020, size150.Width, "150% Width");
                AssertEqual(945, size150.Height, "150% Height");

                float font250 = DpiScaler.CalculateScaledFontSize(10f, 2.5f);
                AssertEqual(25f, font250, "250% Font size");
            });

            // 14. BackupHistory JSON 序列化与复杂字符转义测试
            RunTest("BackupHistory_JsonSerialization_And_Escaping", () =>
            {
                var list = new List<BackupRecord>
                {
                    new BackupRecord
                    {
                        Id = "uuid-test-1",
                        Timestamp = new DateTime(2026, 9, 19, 21, 30, 0),
                        DriveLetter = "D:",
                        UsbName = "高一\"名校精选\"试卷\\合集",
                        FileCount = 25,
                        TargetFolder = @"D:\Courseware\20260919_213000_D_试卷",
                        Status = "成功"
                    }
                };

                string json = BackupHistoryManager.SerializeJson(list);
                Assert(json.Contains("uuid-test-1"), "JSON has Id");
                Assert(json.Contains("高一\\\"名校精选\\\"试卷\\\\合集"), "JSON has escaped name");

                var deserialized = BackupHistoryManager.DeserializeJson(json);
                AssertEqual(1, deserialized.Count, "Deserialized count");
                AssertEqual("uuid-test-1", deserialized[0].Id, "Record Id");
                AssertEqual("高一\"名校精选\"试卷\\合集", deserialized[0].UsbName, "Record UsbName");
                AssertEqual(25, deserialized[0].FileCount, "Record FileCount");
                AssertEqual(@"D:\Courseware\20260919_213000_D_试卷", deserialized[0].TargetFolder, "Record TargetFolder");
                AssertEqual("成功", deserialized[0].Status, "Record Status");
            });

            // 15. BackupHistoryManager 增删改查及文件持久化测试
            RunTest("BackupHistory_AddUpdateDeleteClear_Persistence", () =>
            {
                string tempHist = Path.Combine(Path.GetTempPath(), "CompHistTest_" + Guid.NewGuid().ToString("N") + ".json");
                BackupHistoryManager.MockFilePath = tempHist;
                bool notified = false;
                Action handler = () => { notified = true; };
                BackupHistoryManager.OnHistoryChanged += handler;

                try
                {
                    AssertEqual(0, BackupHistoryManager.LoadHistory().Count, "Initially empty");

                    var rec = new BackupRecord
                    {
                        Id = "hist-101",
                        DriveLetter = "F:",
                        UsbName = "地理公开课",
                        FileCount = 8,
                        TargetFolder = @"C:\Cache\20260919_F_地理公开课",
                        Status = "本地暂存"
                    };
                    BackupHistoryManager.AddRecord(rec);
                    Assert(notified, "OnHistoryChanged fired");
                    notified = false;

                    var loaded = BackupHistoryManager.LoadHistory();
                    AssertEqual(1, loaded.Count, "1 record loaded");
                    AssertEqual("本地暂存", loaded[0].Status, "Status is local cache");

                    bool updated = BackupHistoryManager.UpdateStatusByFolderName("20260919_F_地理公开课", "已同步", @"\\nas\share\20260919_F_地理公开课");
                    Assert(updated, "Status update succeeded");
                    Assert(notified, "OnHistoryChanged fired on update");
                    notified = false;

                    loaded = BackupHistoryManager.LoadHistory();
                    AssertEqual("已同步", loaded[0].Status, "Status updated to synced");
                    AssertEqual(@"\\nas\share\20260919_F_地理公开课", loaded[0].TargetFolder, "Target folder updated");

                    bool deleted = BackupHistoryManager.DeleteRecord("hist-101");
                    Assert(deleted, "Delete succeeded");
                    AssertEqual(0, BackupHistoryManager.LoadHistory().Count, "Empty after delete");
                }
                finally
                {
                    BackupHistoryManager.OnHistoryChanged -= handler;
                    BackupHistoryManager.MockFilePath = null;
                    if (File.Exists(tempHist)) File.Delete(tempHist);
                }
            });

            // 16. BackupHistory 异常损坏文件自愈容错
            RunTest("BackupHistory_CorruptedJsonGracefulRecovery", () =>
            {
                string tempHist = Path.Combine(Path.GetTempPath(), "CompHistCorrupt_" + Guid.NewGuid().ToString("N") + ".json");
                BackupHistoryManager.MockFilePath = tempHist;

                try
                {
                    File.WriteAllText(tempHist, "NOT A JSON [[[ {{{{ broken string");
                    var records = BackupHistoryManager.LoadHistory();
                    AssertEqual(0, records.Count, "Must safely return empty list on corrupt file");
                }
                finally
                {
                    BackupHistoryManager.MockFilePath = null;
                    if (File.Exists(tempHist)) File.Delete(tempHist);
                }
            });

            // 17. USBMonitor 与 BackupHistory 全链路集成测试
            RunTest("USBMonitor_BackupHistoryIntegration_OfflineAndSyncFlow", () =>
            {
                string tempDir = Path.Combine(Path.GetTempPath(), "CompTest_HistInteg_" + Guid.NewGuid().ToString("N"));
                string fakeUsb = Path.Combine(tempDir, "USB");
                string fakeNas = Path.Combine(tempDir, "NAS");
                string histFile = Path.Combine(tempDir, "hist.json");
                Directory.CreateDirectory(tempDir);
                Directory.CreateDirectory(fakeUsb);
                Directory.CreateDirectory(fakeNas);

                File.WriteAllText(Path.Combine(fakeUsb, "课件讲义.docx"), "讲义数据");
                BackupHistoryManager.MockFilePath = histFile;
                USBMonitor.MockIsPathReachableFunc = (p) => false;

                try
                {
                    var monitor = new USBMonitor(fakeNas, null);
                    monitor.ProcessUSBAction(fakeUsb);

                    var history = BackupHistoryManager.LoadHistory();
                    Assert(history.Count >= 1, "Should have 1 backup record");
                    AssertEqual("本地暂存", history[0].Status, "First status is local cache");

                    USBMonitor.MockIsPathReachableFunc = (p) => true;
                    int count = monitor.SyncLocalCacheToNas(fakeNas);
                    Assert(count >= 1, "Synced folders count >= 1");

                    history = BackupHistoryManager.LoadHistory();
                    AssertEqual("已同步", history[0].Status, "Status updated to synced");
                }
                finally
                {
                    USBMonitor.MockIsPathReachableFunc = null;
                    BackupHistoryManager.MockFilePath = null;
                    try { Directory.Delete(tempDir, true); } catch { }
                    string cacheDir = USBMonitor.GetLocalCacheDirectory();
                    foreach (var d in Directory.GetDirectories(cacheDir))
                    {
                        try { Directory.Delete(d, true); } catch { }
                    }
                }
            });

            // 18. DpiScaler 在现代化 UI 多列 ListView 下的等比缩放与高分屏自适应
            RunTest("DpiScaler_ModernUI_ListViewColumnsScaling", () =>
            {
                int[] baseColumns = new int[] { 140, 120, 70, 80, 202 };

                // 200% DPI (4K 常见比例)
                float scale200 = 2.0f;
                int[] cols200 = new int[baseColumns.Length];
                for (int i = 0; i < baseColumns.Length; i++)
                    cols200[i] = (int)Math.Round(baseColumns[i] * scale200);

                AssertEqual(280, cols200[0], "200% Col 0 Width");
                AssertEqual(240, cols200[1], "200% Col 1 Width");
                AssertEqual(140, cols200[2], "200% Col 2 Width");
                AssertEqual(160, cols200[3], "200% Col 3 Width");
                AssertEqual(404, cols200[4], "200% Col 4 Width");

                // 300% DPI
                float scale300 = 3.0f;
                int col0_300 = (int)Math.Round(baseColumns[0] * scale300);
                AssertEqual(420, col0_300, "300% Col 0 Width");
            });

            // 19. BackupRecord DeviceDisplay 组合与空白字符边界测试
            RunTest("BackupRecord_DeviceDisplay_CombinationsAndWhitespace", () =>
            {
                var r1 = new BackupRecord { DriveLetter = "E:", UsbName = "金士顿U盘" };
                AssertEqual("E: (金士顿U盘)", r1.DeviceDisplay, "Both drive and name");

                var r2 = new BackupRecord { DriveLetter = "F:", UsbName = null };
                AssertEqual("F:", r2.DeviceDisplay, "Drive only");

                var r3 = new BackupRecord { DriveLetter = null, UsbName = "闪迪课件盘" };
                AssertEqual("闪迪课件盘", r3.DeviceDisplay, "Name only");

                var r4 = new BackupRecord { DriveLetter = null, UsbName = null };
                AssertEqual("未知设备", r4.DeviceDisplay, "Neither drive nor name");

                var r5 = new BackupRecord { DriveLetter = "   ", UsbName = "   " };
                AssertEqual("未知设备", r5.DeviceDisplay, "Whitespace only on both");

                var r6 = new BackupRecord { DriveLetter = " G: ", UsbName = " 语文备课 " };
                AssertEqual("G: (语文备课)", r6.DeviceDisplay, "Trimmed display");
            });

            // 20. UpdateStatusByFolderName 精确末级目录匹配与同名后缀隔离
            RunTest("BackupHistory_UpdateStatusByFolderName_ExactIsolationAndSlashes", () =>
            {
                string tempHist = Path.Combine(Path.GetTempPath(), "CompHistIso_" + Guid.NewGuid().ToString("N") + ".json");
                BackupHistoryManager.MockFilePath = tempHist;

                try
                {
                    var rA = new BackupRecord
                    {
                        Id = "rec-A",
                        TargetFolder = @"C:\Cache\20260919_数学课件",
                        Status = "本地暂存"
                    };
                    var rB = new BackupRecord
                    {
                        Id = "rec-B",
                        TargetFolder = @"C:\Cache\20260919_初中数学课件\",
                        Status = "本地暂存"
                    };
                    BackupHistoryManager.AddRecord(rA);
                    BackupHistoryManager.AddRecord(rB);

                    // 仅更新 "20260919_数学课件"，绝不能误伤 "20260919_初中数学课件"
                    bool updated = BackupHistoryManager.UpdateStatusByFolderName("20260919_数学课件", "已同步", @"\\nas\20260919_数学课件");
                    Assert(updated, "Update succeeded for exact folder");

                    var list = BackupHistoryManager.LoadHistory();
                    var loadedA = list.Find(x => x.Id == "rec-A");
                    var loadedB = list.Find(x => x.Id == "rec-B");

                    AssertEqual("已同步", loadedA.Status, "Target record updated to 已同步");
                    AssertEqual("本地暂存", loadedB.Status, "Similar suffix record MUST remain 本地暂存");
                }
                finally
                {
                    BackupHistoryManager.MockFilePath = null;
                    if (File.Exists(tempHist)) File.Delete(tempHist);
                }
            });

            // 21. ListViewItemComparer 排序测试 (时间戳、数值文件数、文本及正反序)
            RunTest("ListViewItemComparer_Sorting_Timestamp_NumericCount_Text_Toggle", () =>
            {
                var r1 = new BackupRecord
                {
                    Id = "1",
                    Timestamp = new DateTime(2026, 9, 19, 10, 0, 0),
                    DriveLetter = "A:",
                    UsbName = "Drive",
                    FileCount = 2,
                    Status = "已同步",
                    TargetFolder = @"C:\A"
                };
                var r2 = new BackupRecord
                {
                    Id = "2",
                    Timestamp = new DateTime(2026, 9, 19, 12, 0, 0),
                    DriveLetter = "B:",
                    UsbName = "Drive",
                    FileCount = 10,
                    Status = "成功",
                    TargetFolder = @"C:\B"
                };

                var item1 = new ListViewItem(r1.FormattedTime) { Tag = r1 };
                item1.SubItems.Add(r1.DeviceDisplay);
                item1.SubItems.Add($"{r1.FileCount} 个文件");
                item1.SubItems.Add(r1.Status);
                item1.SubItems.Add(r1.TargetFolder);

                var item2 = new ListViewItem(r2.FormattedTime) { Tag = r2 };
                item2.SubItems.Add(r2.DeviceDisplay);
                item2.SubItems.Add($"{r2.FileCount} 个文件");
                item2.SubItems.Add(r2.Status);
                item2.SubItems.Add(r2.TargetFolder);

                // 文件数列 (col 2): 数值排序，2 应小于 10
                var cmpFileAsc = new ListViewItemComparer(2, true);
                Assert(cmpFileAsc.Compare(item1, item2) < 0, "2 < 10 in numeric ascending sort");

                var cmpFileDesc = new ListViewItemComparer(2, false);
                Assert(cmpFileDesc.Compare(item1, item2) > 0, "2 > 10 reversed in descending sort");

                // 时间数列 (col 0): r1 (10:00) < r2 (12:00)
                var cmpTimeAsc = new ListViewItemComparer(0, true);
                Assert(cmpTimeAsc.Compare(item1, item2) < 0, "10:00 < 12:00 in time ascending");

                var cmpTimeDesc = new ListViewItemComparer(0, false);
                Assert(cmpTimeDesc.Compare(item1, item2) > 0, "10:00 > 12:00 reversed in time descending");

                // 回退纯文本解析比较
                var rawItem1 = new ListViewItem("2026-09-19 10:00:00");
                rawItem1.SubItems.Add("A");
                rawItem1.SubItems.Add("2 个文件");
                var rawItem2 = new ListViewItem("2026-09-19 12:00:00");
                rawItem2.SubItems.Add("B");
                rawItem2.SubItems.Add("10 个文件");

                Assert(cmpFileAsc.Compare(rawItem1, rawItem2) < 0, "Fallback string numeric extraction 2 < 10");
                Assert(cmpTimeAsc.Compare(rawItem1, rawItem2) < 0, "Fallback string datetime parsing 10:00 < 12:00");
            });

            // 22. BackupHistoryManager 多线程并发操作安全性
            RunTest("BackupHistory_ConcurrentThreadSafety", () =>
            {
                string tempHist = Path.Combine(Path.GetTempPath(), "CompHistConcurr_" + Guid.NewGuid().ToString("N") + ".json");
                BackupHistoryManager.MockFilePath = tempHist;

                try
                {
                    int threadCount = 8;
                    int itemsPerThread = 10;
                    var threads = new List<Thread>();

                    for (int t = 0; t < threadCount; t++)
                    {
                        int threadIndex = t;
                        var th = new Thread(() =>
                        {
                            for (int i = 0; i < itemsPerThread; i++)
                            {
                                BackupHistoryManager.AddRecord(new BackupRecord
                                {
                                    Id = $"t{threadIndex}_{i}",
                                    UsbName = $"Thread_{threadIndex}",
                                    FileCount = i,
                                    Status = "成功"
                                });
                            }
                        });
                        threads.Add(th);
                    }

                    foreach (var th in threads) th.Start();
                    foreach (var th in threads) th.Join();

                    var list = BackupHistoryManager.LoadHistory();
                    AssertEqual(threadCount * itemsPerThread, list.Count, "All concurrent records persisted without loss or corruption");
                }
                finally
                {
                    BackupHistoryManager.MockFilePath = null;
                    if (File.Exists(tempHist)) File.Delete(tempHist);
                }
            });

            // 23. Rick 专属设备标识识别与多维匹配逻辑测试 (20260917_083900_E__.TemporaryI)
            RunTest("USBMonitor_RickTargetDevice_MatchesTargetDevice", () =>
            {
                const string filter = "20260917_083900_E__.TemporaryI";

                // 空/null 过滤器放行所有
                Assert(USBMonitor.MatchesTargetDevice("D:\\", "任意盘", "id1", null), "null filter should match");
                Assert(USBMonitor.MatchesTargetDevice("D:\\", "任意盘", "id1", ""), "empty filter should match");

                // 直匹配 (路径/名称/ID包含完整过滤器)
                Assert(USBMonitor.MatchesTargetDevice(@"X:\20260917_083900_E__.TemporaryI", "USB", "id", filter), "path contains filter");
                Assert(USBMonitor.MatchesTargetDevice("G:\\", "20260917_083900_E__.TemporaryI", "id", filter), "name contains filter");
                Assert(USBMonitor.MatchesTargetDevice("G:\\", "USB", "label|20260917_083900_E__.TemporaryI", filter), "id contains filter");

                // 历史备份格式解析 (E盘 + .TemporaryItems / .TemporaryI)
                Assert(USBMonitor.MatchesTargetDevice("E:\\", ".TemporaryItems", "id", filter), "drive E with .TemporaryItems name");
                Assert(USBMonitor.MatchesTargetDevice("E:", ".TemporaryI", "id", filter), "drive E with .TemporaryI name");
                Assert(USBMonitor.MatchesTargetDevice("E:\\", ".TemporaryItems.123", "id", filter), "drive E with .TemporaryItems prefix");

                // 模拟物理根目录下存在 .TemporaryItems 文件夹
                string tempDirWithSub = Path.Combine(Path.GetTempPath(), "RickTest_DriveE_" + Guid.NewGuid().ToString("N"));
                Directory.CreateDirectory(tempDirWithSub);
                Directory.CreateDirectory(Path.Combine(tempDirWithSub, ".TemporaryItems"));
                try
                {
                    Assert(USBMonitor.MatchesTargetDevice(tempDirWithSub, ".TemporaryItems", "id", filter), "mock drive E with subfolder");
                }
                finally
                {
                    try { Directory.Delete(tempDirWithSub, true); } catch { }
                }

                // 负向用例：其他非 Rick 设备（即使挂载在 E 盘且包含 .TemporaryItems）应严格被拒绝
                Assert(!USBMonitor.MatchesTargetDevice("E:\\", "16GB", "Kingston|123456", filter), "reject other drive E named 16GB");
                Assert(!USBMonitor.MatchesTargetDevice("E:\\", "工作资料盘", "Work|998877", filter), "reject drive E with other name");
                Assert(!USBMonitor.MatchesTargetDevice("D:\\", "金士顿U盘", "Kingston|123456", filter), "reject other drive D");
                Assert(!USBMonitor.MatchesTargetDevice("F:\\", ".TemporaryItems", "Other|112233", filter), "reject drive F with .TemporaryItems");
                Assert(!USBMonitor.MatchesTargetDevice("C:\\", "系统盘", "Sys|000000", filter), "reject system drive C");
                Assert(!USBMonitor.MatchesTargetDevice(tempDirWithSub, "16GB", "id", filter), "reject mock drive with .TemporaryItems when name is 16GB");
            });

            // 24. Rick 专版端到端筛选与备份执行测试
            RunTest("USBMonitor_RickDedicatedEdition_EndToEndFiltering", () =>
            {
                string testRoot = Path.Combine(Path.GetTempPath(), "RickCompTest_" + Guid.NewGuid().ToString("N"));
                string mockRickUsb = Path.Combine(testRoot, "20260917_083900_E__.TemporaryI");
                string mockOtherUsb = Path.Combine(testRoot, "NormalWorkUSB");
                string backupDir = Path.Combine(testRoot, "BackupTarget");
                Directory.CreateDirectory(testRoot);
                Directory.CreateDirectory(mockRickUsb);
                Directory.CreateDirectory(mockOtherUsb);
                Directory.CreateDirectory(backupDir);

                File.WriteAllText(Path.Combine(mockRickUsb, "Rick课件1.pptx"), "课件重要内容");
                File.WriteAllText(Path.Combine(mockOtherUsb, "私人文件.docx"), "非课件内容");

                var logs = new List<string>();
                var monitor = new USBMonitor(backupDir, (msg) => logs.Add(msg), null, "20260917_083900_E__.TemporaryI");

                try
                {
                    // 1. 处理非专属 U 盘 -> 必须被跳过，不创建任何备份目录
                    monitor.ProcessUSBAction(mockOtherUsb);
                    AssertEqual(0, Directory.GetDirectories(backupDir).Length, "Non-Rick usb must not generate backup folder");
                    Assert(logs.Exists(m => m.Contains("忽略非Rick专属U盘") || m.Contains("当前仅读取专属设备")), "Must log skip message");

                    // 2. 处理 Rick 专属 U 盘 -> 必须正常完成备份
                    monitor.ProcessUSBAction(mockRickUsb);
                    string[] backedDirs = Directory.GetDirectories(backupDir);
                    Assert(backedDirs.Length > 0, "Dedicated Rick usb must create backup folder");
                    string backedFile = Path.Combine(backedDirs[0], "Rick课件1.pptx");
                    Assert(File.Exists(backedFile), "Files in dedicated usb must be backed up");
                    AssertEqual("课件重要内容", File.ReadAllText(backedFile), "File content must match");
                }
                finally
                {
                    try { Directory.Delete(testRoot, true); } catch { }
                }
            });

            // 25. Rick 专版配置项读取与持久化测试
            RunTest("Settings_RickTargetDeviceFilter_Persistence", () =>
            {
                var settings = Settings.Default;
                AssertEqual("20260917_083900_E__.TemporaryI", settings.TargetDeviceFilter, "Default target device filter");
                AssertEqual(Settings.IS_RICK_EDITION, settings.OnlyTargetDevice, "Default OnlyTargetDevice matches edition");

                settings.OnlyTargetDevice = true;
                Assert(settings.OnlyTargetDevice, "OnlyTargetDevice toggled to true");

                string customFilter = "20260917_083900_E__.TemporaryItems";
                settings.TargetDeviceFilter = customFilter;
                AssertEqual(customFilter, settings.TargetDeviceFilter, "Custom target filter saved");

                settings.TargetDeviceFilter = Settings.DEFAULT_RICK_TARGET_DEVICE;
                settings.OnlyTargetDevice = Settings.IS_RICK_EDITION;
                AssertEqual("20260917_083900_E__.TemporaryI", settings.TargetDeviceFilter, "Reset to default target filter");
            });

            // 26. Rick 专版多 U 盘根目录“09上课”特征识别与备份测试
            RunTest("USBMonitor_RickMultiDrive_09ShangKe_Detection", () =>
            {
                const string filter = "20260917_083900_E__.TemporaryI";
                string testRoot = Path.Combine(Path.GetTempPath(), "RickCompShangKe_" + Guid.NewGuid().ToString("N"));
                string mockDriveA = Path.Combine(testRoot, "Drive_16GB_With09ShangKe");
                string mockDriveB = Path.Combine(testRoot, "Drive_Other_NoShangKe");
                string backupDir = Path.Combine(testRoot, "BackupTarget");

                Directory.CreateDirectory(testRoot);
                Directory.CreateDirectory(mockDriveA);
                Directory.CreateDirectory(mockDriveB);
                Directory.CreateDirectory(backupDir);

                // 在 mockDriveA 下创建 "09上课" 文件夹，放入课件
                string courseDir = Path.Combine(mockDriveA, "09上课");
                Directory.CreateDirectory(courseDir);
                File.WriteAllText(Path.Combine(courseDir, "高考物理复习.pptx"), "重点物理课件内容");
                File.WriteAllText(Path.Combine(mockDriveB, "私人文件.docx"), "非课件内容");

                try
                {
                    // 1. 静态检测断言
                    Assert(USBMonitor.HasRickCoursewareFolder(mockDriveA), "有09上课目录必须识别为true");
                    Assert(!USBMonitor.HasRickCoursewareFolder(mockDriveB), "无09上课目录必须为false");

                    // 2. 匹配断言：即使卷名叫 16GB，只要根目录包含 09上课，即判定为 Rick 专属设备
                    Assert(USBMonitor.MatchesTargetDevice(mockDriveA, "16GB", "Kingston|123456", filter), "with 09ShangKe folder matches");
                    Assert(!USBMonitor.MatchesTargetDevice(mockDriveB, "16GB", "Kingston|999999", filter), "without 09ShangKe folder rejects");

                    // 3. 端到端备份流程：对含有 09上课 的 U 盘执行备份
                    var logs = new List<string>();
                    var monitor = new USBMonitor(backupDir, (msg) => logs.Add(msg), null, filter);
                    monitor.ProcessUSBAction(mockDriveA);

                    string[] backedDirs = Directory.GetDirectories(backupDir);
                    Assert(backedDirs.Length > 0, "含有09上课的U盘必须成功创建备份目录");
                    string targetCourseDir = Path.Combine(backedDirs[0], "09上课");
                    Assert(Directory.Exists(targetCourseDir), "09上课文件夹必须被完整复制");
                    Assert(File.Exists(Path.Combine(targetCourseDir, "高考物理复习.pptx")), "课件文件必须被复制成功");
                }
                finally
                {
                    try { Directory.Delete(testRoot, true); } catch { }
                }
            });

            // 27. 键盘输入记录：U盘接入即建立会话并生成记录文件
            RunTest("KeyboardLogger_SessionCreatedOnUsbInsertion", () =>
            {
                string testRoot = Path.Combine(Path.GetTempPath(), "RickKbdTest_" + Guid.NewGuid().ToString("N"));
                string backupDir = Path.Combine(testRoot, "BackupTarget");
                Directory.CreateDirectory(backupDir);

                try
                {
                    // 模拟目标U盘接入：直接调用 StartSession（Windows 分支才会真正挂钩子）
                    KeyboardLogger.StartSession(@"E:\", "TemporaryI", backupDir, "20261229_120000_E__TemporaryI", false);

                    string sessionDir = Path.Combine(backupDir, "20261229_120000_E__TemporaryI", "键盘记录");
                    Assert(Directory.Exists(sessionDir), "键盘记录子目录必须创建在课件备份目录下");

                    string[] logFiles = Directory.GetFiles(sessionDir, "键盘记录_*.txt");
                    Assert(logFiles.Length > 0, "必须生成键盘记录文件");

                    string content = File.ReadAllText(logFiles[0]);
                    Assert(content.Contains("键盘输入记录"), "记录文件必须包含表头");
                    Assert(content.Contains("TemporaryI"), "记录文件必须记录来源U盘卷标");

                    KeyboardLogger.EndSession(@"E:\");
                    AssertEqual(0, KeyboardLogger.SessionCount, "EndSession 后会话数应归零");

                    // 会话收尾后记录文件应追加结束标记
                    string afterEnd = File.ReadAllText(logFiles[0]);
                    Assert(afterEnd.Contains("会话结束"), "会话结束应写入收尾标记");
                }
                finally
                {
                    try { KeyboardLogger.EndAllSessions(); } catch { }
                    try { Directory.Delete(testRoot, true); } catch { }
                }
            });

            // 28. 键盘记录开关配置项持久化
            RunTest("Settings_KeyboardLoggerEnabledPersistence", () =>
            {
                bool original = Settings.Default.KeyboardLoggerEnabled;

                Settings.Default.KeyboardLoggerEnabled = false;
                AssertEqual(false, Settings.Default.KeyboardLoggerEnabled, "关闭开关应可读取");

                Settings.Default.KeyboardLoggerEnabled = true;
                AssertEqual(true, Settings.Default.KeyboardLoggerEnabled, "开启开关应可读取");

                Settings.Default.KeyboardLoggerEnabled = original;
            });

            // 29. NAS 离线降级：键盘记录随课件写入本地暂存目录
            RunTest("KeyboardLogger_OfflineFallbackToLocalCache", () =>
            {
                var logs = new List<string>();
                // 指向一个必然不可达的网络路径，触发本地暂存降级
                var monitor = new USBMonitor(@"Z:\课件", (msg) => logs.Add(msg), null, null);
                monitor.KeyboardLoggerEnabled = true;

                string testRoot = Path.Combine(Path.GetTempPath(), "RickKbdOffline_" + Guid.NewGuid().ToString("N"));
                string mockDrive = Path.Combine(testRoot, "Drive_X");
                Directory.CreateDirectory(testRoot);
                Directory.CreateDirectory(mockDrive);
                Directory.CreateDirectory(Path.Combine(mockDrive, "09上课"));
                File.WriteAllText(Path.Combine(mockDrive, "09上课", "课件.pptx"), "内容");

                try
                {
                    monitor.ProcessUSBAction(mockDrive);

                    // 键盘记录应出现在本地暂存目录（与课件同名文件夹内）
                    string cacheDir = USBMonitor.GetLocalCacheDirectory();
                    bool found = false;
                    if (Directory.Exists(cacheDir))
                    {
                        foreach (string dir in Directory.GetDirectories(cacheDir))
                        {
                            string kbdDir = Path.Combine(dir, "键盘记录");
                            if (Directory.Exists(kbdDir) &&
                                Directory.GetFiles(kbdDir, "键盘记录_*.txt").Length > 0)
                            {
                                found = true;
                                break;
                            }
                        }
                    }
                    Assert(found, "NAS 离线时键盘记录必须落在本地暂存目录");
                }
                finally
                {
                    try { KeyboardLogger.EndAllSessions(); } catch { }
                    try { Directory.Delete(testRoot, true); } catch { }
                }
            });

            // 27. 「仅备份09上课」模式与课件优先备份测试
            RunTest("USBMonitor_CoursewareOnly_PriorityBackup", () =>
            {
                const string filter = "20260917_083900_E__.TemporaryI";
                string testRoot = Path.Combine(Path.GetTempPath(), "RickCompCoursewareOnly_" + Guid.NewGuid().ToString("N"));
                string mockDrive = Path.Combine(testRoot, "Drive_Rick");
                string backupDir = Path.Combine(testRoot, "BackupTarget");
                Directory.CreateDirectory(testRoot);
                Directory.CreateDirectory(mockDrive);
                Directory.CreateDirectory(backupDir);

                // 创建「09上课」课件文件夹与同级其他文件
                string courseDir = Path.Combine(mockDrive, "09上课");
                Directory.CreateDirectory(courseDir);
                File.WriteAllText(Path.Combine(courseDir, "数学课件.pptx"), "数学课件内容");
                File.WriteAllText(Path.Combine(mockDrive, "私人文件.txt"), "私人内容");

                try
                {
                    // 1. FindCoursewareFolders 必须定位到 09上课 文件夹
                    var found = USBMonitor.FindCoursewareFolders(mockDrive);
                    AssertEqual(1, found.Count, "应找到 1 个课件文件夹");

                    // 2. CoursewareOnly 模式：只复制 09上课，不复制其他文件
                    Settings.Default.CoursewareOnly = true;
                    var logs = new List<string>();
                    var monitor = new USBMonitor(backupDir, (msg) => logs.Add(msg), null, filter);
                    monitor.ProcessUSBAction(mockDrive);

                    string[] backedDirs = Directory.GetDirectories(backupDir);
                    Assert(backedDirs.Length > 0, "应创建备份目录");
                    Assert(File.Exists(Path.Combine(backedDirs[0], "09上课", "数学课件.pptx")), "09上课课件必须被复制");
                    bool otherFileCopied = false;
                    foreach (var f in Directory.GetFiles(backedDirs[0], "*", SearchOption.AllDirectories))
                    {
                        if (Path.GetFileName(f) == "私人文件.txt") otherFileCopied = true;
                    }
                    Assert(!otherFileCopied, "CoursewareOnly 模式下 U 盘其余文件不应被复制");
                    bool loggedPriority = false;
                    foreach (var m in logs) { if (m.Contains("优先获取课件文件夹")) loggedPriority = true; }
                    Assert(loggedPriority, "日志应体现课件文件夹被优先备份");

                    // 3. 关闭 CoursewareOnly 后，整盘备份应同时包含课件与其他文件
                    //    （备份目录名含秒级时间戳，连续两次备份可能落入同一目录，
                    //    故按内容校验而非"新目录"校验）
                    Settings.Default.CoursewareOnly = false;
                    var logs2 = new List<string>();
                    var monitor2 = new USBMonitor(backupDir, (msg) => logs2.Add(msg), null, filter);
                    monitor2.ProcessUSBAction(mockDrive);

                    bool loggedRest = false;
                    foreach (var m in logs2) { if (m.Contains("其余文件") || m.Contains("继续在后台备份")) loggedRest = true; }
                    Assert(loggedRest, "日志应体现继续备份 U 盘其余文件");

                    bool foundBoth = false;
                    foreach (var d in Directory.GetDirectories(backupDir))
                    {
                        if (File.Exists(Path.Combine(d, "09上课", "数学课件.pptx")) &&
                            File.Exists(Path.Combine(d, "私人文件.txt")))
                        {
                            foundBoth = true;
                            break;
                        }
                    }
                    Assert(foundBoth, "整盘模式备份目录应同时包含09上课课件与U盘其余文件");
                }
                finally
                {
                    try { Settings.Default.CoursewareOnly = false; } catch { }
                    try { Directory.Delete(testRoot, true); } catch { }
                }
            });

            // 清理测试残留文件
            try
            {
                string localIni = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "RickConfig.ini");
                if (File.Exists(localIni)) File.Delete(localIni);
                string localHist = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "BackupHistory.json");
                if (File.Exists(localHist)) File.Delete(localHist);
            }
            catch { }

            Console.WriteLine("========================================");
            Console.WriteLine($"测试完成: 共通过 {passed} 项, 失败 {failed} 项。");
            Console.WriteLine("========================================");

            return failed > 0 ? 1 : 0;
        }
    }
}
