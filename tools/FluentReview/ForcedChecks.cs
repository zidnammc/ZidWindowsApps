using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using Microsoft.Win32;
using ZidWindowsApps;

/// <summary>Paksa uninstall: entri tanpa uninstaller tampil, proses dihentikan, entri uninstall + folder menjadi sisa.</summary>
static partial class Review
{
    static string CreateBrokenEntry(string tag, string install)
    {
        Directory.CreateDirectory(install);
        File.Copy(Path.Combine(Environment.SystemDirectory, "PING.EXE"), Path.Combine(install, tag.ToLowerInvariant() + "tool.exe"));
        var entry = @"Software\Microsoft\Windows\CurrentVersion\Uninstall\" + tag;
        using var key = Registry.CurrentUser.CreateSubKey(entry);
        key.SetValue("DisplayName", tag + " Portable Tool");
        key.SetValue("Publisher", tag + " Labs");
        key.SetValue("InstallLocation", install);
        return entry;
    }

    static void CheckForcedUninstall()
    {
        var tag = "Zlp" + Guid.NewGuid().ToString("N")[..6];
        var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        var install = Path.Combine(local, "Programs", tag + " Tool");
        var portable = Path.Combine(Path.GetTempPath(), tag + " Portable");
        string? entry = null;
        Process? running = null;
        try
        {
            entry = CreateBrokenEntry(tag, install);
            var app = InstalledAppsService.GetInstalledApps().FirstOrDefault(a => a.Name == tag + " Portable Tool");
            Assert(app != null && app.MissingUninstaller, "Entri tanpa uninstaller tampil di daftar dan ditandai");
            Assert(LeftoverService.IsDeletableKey(@"Software\Microsoft\Windows\CurrentVersion\Uninstall\" + tag) &&
                   LeftoverService.IsDeletableKey(@"SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Uninstall\" + tag) &&
                   !LeftoverService.IsDeletableKey(@"Software\Microsoft\Windows\CurrentVersion\Uninstall"), "Whitelist entri uninstall");

            var exe = Path.Combine(install, tag.ToLowerInvariant() + "tool.exe");
            running = Process.Start(new ProcessStartInfo(exe, "-n 120 127.0.0.1") { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true });
            InstalledAppsService.PrepareForcedUninstall(app!);
            Assert(running!.WaitForExit(5000), "Paksa uninstall menghentikan proses dari folder instalasi");

            var threw = false;
            try { LeftoverService.Find(app!, Array.Empty<string>(), Array.Empty<InstalledApp>()); }
            catch (InvalidOperationException) { threw = true; }
            Assert(threw, "Tanpa paksa, aplikasi yang masih terdaftar tidak dipindai");

            var found = LeftoverService.Find(app!, Array.Empty<string>(), Array.Empty<InstalledApp>(), LeftoverScanMode.Standar, forced: true);
            var entryItem = found.FirstOrDefault(i => i.Kind == LeftoverKind.RegistryKey && !i.IsHklm && i.Target.Equals(@"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\" + tag, StringComparison.OrdinalIgnoreCase));
            var folderItem = found.FirstOrDefault(i => i.Kind == LeftoverKind.Folder && i.Target.Equals(install, StringComparison.OrdinalIgnoreCase));
            Assert(entryItem is { Selected: true } && folderItem is { Selected: true }, "Entri uninstall dan folder instalasi jadi sisa Tinggi: " + string.Join(" | ", found.Select(f => f.Display)));
            var result = LeftoverService.RemoveAll(new[] { entryItem!, folderItem! }, Array.Empty<InstalledApp>(), Array.Empty<string>());
            Assert(result.Failures.Count == 0, "Hapus sisa paksa: " + string.Join("; ", result.Failures));
            using (var key = Registry.CurrentUser.OpenSubKey(entry)) Assert(key == null, "Entri uninstall terhapus");
            Assert(!Directory.Exists(install), "Folder instalasi terhapus");
            using (var key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Uninstall")) Assert(key != null, "Key Uninstall induk tetap ada");

            // Aplikasi portabel dari folder
            Assert(InstalledAppsService.FromFolder(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), Array.Empty<InstalledApp>(), out _) == null &&
                   InstalledAppsService.FromFolder(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Common Files", "System"), Array.Empty<InstalledApp>(), out _) == null,
                "Folder wadah/milik Windows ditolak");
            Directory.CreateDirectory(portable);
            File.Copy(Path.Combine(Environment.SystemDirectory, "PING.EXE"), Path.Combine(portable, tag.ToLowerInvariant() + "portable.exe"));
            var loose = InstalledAppsService.FromFolder(portable, Array.Empty<InstalledApp>(), out var error);
            Assert(loose is { IsPortable: true, MissingUninstaller: true } && loose.InstallLocation.Equals(PathGuard.Normalize(portable), StringComparison.OrdinalIgnoreCase), "Aplikasi portabel: " + error);
            InstalledAppsService.PrepareForcedUninstall(loose!);
            var portableFound = LeftoverService.Find(loose!, Array.Empty<string>(), Array.Empty<InstalledApp>(), LeftoverScanMode.Cepat, forced: true);
            Assert(portableFound.Any(i => i.Kind == LeftoverKind.Folder && i.Target.Equals(PathGuard.Normalize(portable), StringComparison.OrdinalIgnoreCase) && i.Selected), "Folder portabel jadi sisa Tinggi");
            Console.WriteLine("PASS paksa uninstall: entri tanpa uninstaller tampil, proses dihentikan, entri uninstall + folder terhapus, folder portabel, folder Windows ditolak");
        }
        finally
        {
            try { if (running is { HasExited: false }) running.Kill(); } catch { }
            running?.Dispose();
            foreach (var dir in new[] { install, portable })
                if (Directory.Exists(dir)) Directory.Delete(dir, true);
            if (entry != null) Registry.CurrentUser.DeleteSubKeyTree(entry, false);
            if (Directory.Exists(AppPaths.RegistryBackupDirectory))
                foreach (var file in Directory.GetFiles(AppPaths.RegistryBackupDirectory, "*" + tag + "*")) File.Delete(file);
        }
    }
}
