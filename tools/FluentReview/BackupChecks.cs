using System;
using System.IO;
using System.Linq;
using System.Text;
using Microsoft.Win32;
using ZidWindowsApps;

/// <summary>Folder sistem Windows tidak pernah diusulkan; cadangan registry/task bisa dipulihkan dan dihapus setelah 30 hari.</summary>
static partial class Review
{
    static void CheckSystemFoldersAndBackups()
    {
        var tag = "Zlb" + Guid.NewGuid().ToString("N")[..6];
        var programFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        var programFilesX86 = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86);
        var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        var data = Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData);
        var install = Path.Combine(local, "Programs", tag + " Vantage");
        var regKey = @"Software\" + tag + @"Bak\Product";
        var task = @"\" + tag + "Task";
        var oldBackup = Path.Combine(AppPaths.RegistryBackupDirectory, "20200101-000000-" + tag + "-old.reg");
        try
        {
            // ---------------- folder milik Windows
            foreach (var path in new[]
                     {
                         Path.Combine(programFiles, "Common Files", "System"), Path.Combine(programFilesX86, "Common Files", "System", "ado"),
                         Path.Combine(programFiles, "Common Files", "Microsoft Shared"), Path.Combine(data, "Microsoft", "Windows", "WER"),
                         Path.Combine(local, "Microsoft", "Edge"), Path.Combine(programFiles, "WindowsApps"), Path.GetTempPath(),
                     })
                Assert(PathGuard.IsProtected(path), "Folder sistem harus dilindungi: " + path);
            var programs = Environment.GetFolderPath(Environment.SpecialFolder.Programs);
            foreach (var path in new[] { programs, Path.Combine(programs, "Accessibility"), Path.Combine(programs, "Windows PowerShell", "x.lnk"), Path.Combine(programs, "Startup") })
                Assert(PathGuard.IsProtected(path), "Start Menu bawaan Windows harus dilindungi: " + path);
            foreach (var path in new[] { Path.Combine(programFiles, "Vendor"), Path.Combine(local, "Vendor"), Path.Combine(Path.GetTempPath(), "VendorTemp"),
                         Path.Combine(programs, "Vendor"), Path.Combine(programs, "Vendor.lnk"), Path.Combine(programs, "Startup", "Vendor.lnk") })
                Assert(!PathGuard.IsProtected(path), "Folder aplikasi biasa tidak boleh dilindungi: " + path);

            // Exe bernama "...System..." (seperti add-in Lenovo Vantage) dulu membuat Common Files\System dianggap mirip.
            Directory.CreateDirectory(install);
            File.Copy(Path.Combine(Environment.SystemDirectory, "PING.EXE"), Path.Combine(install, tag + "SystemAddin.exe"));
            File.Copy(Path.Combine(Environment.SystemDirectory, "PING.EXE"), Path.Combine(install, "SystemUpdate.exe"));
            var app = new InstalledApp
            {
                Name = tag + " Vantage Service",
                Publisher = "Lenovo Group Ltd.",
                InstallLocation = install,
                RegistryView = "HKCU",
                RegistrySubKey = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\{" + Guid.NewGuid() + "}",
            };
            LeftoverService.CaptureFingerprint(app);
            Directory.Delete(install, true);
            var found = LeftoverService.Find(app, Array.Empty<string>(), Array.Empty<InstalledApp>(), LeftoverScanMode.Mendalam);
            Assert(found.Where(i => i.Kind is LeftoverKind.Folder or LeftoverKind.File).All(i => !PathGuard.IsSystemOwned(i.Target) && !i.Target.Contains(@"Common Files\System", StringComparison.OrdinalIgnoreCase)),
                "Folder sistem Windows diusulkan: " + string.Join(" | ", found.Select(f => f.Display)));
            Assert(!LeftoverService.TryRemove(new LeftoverItem { Kind = LeftoverKind.Folder, Target = Path.Combine(programFiles, "Common Files", "System") }, out _),
                "Penghapusan folder sistem harus ditolak");
            Console.WriteLine("PASS folder sistem Windows (Common Files\\System, Microsoft, WindowsApps, Temp) dilindungi dan tidak pernah diusulkan");

            // ---------------- pulihkan cadangan registry
            using (var key = Registry.CurrentUser.CreateSubKey(regKey)) key.SetValue("Marker", "restore-me");
            Assert(LeftoverService.TryRemove(new LeftoverItem { Kind = LeftoverKind.RegistryKey, Target = regKey }, out var regError), "Hapus key fixture: " + regError);
            using (var key = Registry.CurrentUser.OpenSubKey(regKey)) Assert(key == null, "Key fixture terhapus");
            var regEntry = BackupService.List().First(e => e.Target.Equals(@"HKEY_CURRENT_USER\" + regKey, StringComparison.OrdinalIgnoreCase));
            Assert(!regEntry.IsTask && !regEntry.NeedsAdmin && regEntry.KindText == "Registry", "Entri cadangan registry");
            Assert(BackupService.Restore(regEntry, out var restoreError), "Pulihkan registry: " + restoreError);
            using (var key = Registry.CurrentUser.OpenSubKey(regKey)) Assert((key?.GetValue("Marker") as string) == "restore-me", "Key fixture kembali setelah dipulihkan");

            // Cadangan HKCU yang disisipi key HKLM (mis. oleh program tanpa hak admin) harus ditolak seluruhnya.
            var tampered = Path.Combine(AppPaths.RegistryBackupDirectory, "20990101-000000-" + tag + "-tampered.reg");
            File.WriteAllText(tampered, File.ReadAllText(regEntry.Path) + "\r\n[HKEY_LOCAL_MACHINE\\SOFTWARE\\" + tag + "Evil]\r\n\"x\"=\"y\"\r\n", Encoding.Unicode);
            var tamperedEntry = BackupService.List().First(e => e.Path.Equals(tampered, StringComparison.OrdinalIgnoreCase));
            Assert(!tamperedEntry.NeedsAdmin && !BackupService.Restore(tamperedEntry, out var tamperError) && tamperError.Contains("di luar"), "Cadangan dengan key HKLM tambahan ditolak");
            using (var key = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\" + tag + "Evil")) Assert(key == null, "Key HKLM sisipan tidak dibuat");

            // ---------------- pulihkan cadangan scheduled task
            var created = SystemTool.Run("schtasks.exe", 30000, "/Create", "/TN", task, "/TR", "cmd.exe /c exit", "/SC", "ONCE", "/ST", "23:59", "/F");
            Assert(created.Code == 0, "Task fixture: " + created.Output);
            Assert(LeftoverService.TryRemove(new LeftoverItem { Kind = LeftoverKind.ScheduledTask, Target = task }, out var taskError), "Hapus task fixture: " + taskError);
            Assert(SystemTool.Run("schtasks.exe", 30000, "/Query", "/TN", task).Code != 0, "Task fixture terhapus");
            var taskEntry = BackupService.List().First(e => e.IsTask && e.Target.Equals(task, StringComparison.OrdinalIgnoreCase));
            Assert(BackupService.Restore(taskEntry, out var taskRestoreError), "Pulihkan task: " + taskRestoreError);
            Assert(SystemTool.Run("schtasks.exe", 30000, "/Query", "/TN", task).Code == 0, "Task fixture kembali setelah dipulihkan");

            // ---------------- retensi 30 hari
            File.WriteAllText(oldBackup, "Windows Registry Editor Version 5.00");
            File.SetLastWriteTimeUtc(oldBackup, DateTime.UtcNow.AddDays(-(BackupService.RetentionDays + 1)));
            Assert(BackupService.CleanupOld() >= 1 && !File.Exists(oldBackup) && File.Exists(regEntry.Path) && File.Exists(taskEntry.Path), "Retensi 30 hari");
            Assert(!BackupService.Restore(regEntry with { Path = Path.Combine(Path.GetTempPath(), "luar.reg") }, out _), "File di luar folder cadangan ditolak");
            Console.WriteLine("PASS cadangan: pulihkan .reg dan task .xml, file > 30 hari dihapus, file di luar folder cadangan dan key sisipan ditolak");
        }
        finally
        {
            if (Directory.Exists(install)) Directory.Delete(install, true);
            Registry.CurrentUser.DeleteSubKeyTree(@"Software\" + tag + "Bak", false);
            SystemTool.Run("schtasks.exe", 30000, "/Delete", "/TN", task, "/F");
            if (File.Exists(oldBackup)) File.Delete(oldBackup);
            if (Directory.Exists(AppPaths.RegistryBackupDirectory))
                foreach (var file in Directory.GetFiles(AppPaths.RegistryBackupDirectory, "*" + tag + "*")) File.Delete(file);
        }
    }
}
