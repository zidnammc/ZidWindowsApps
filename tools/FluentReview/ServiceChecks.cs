using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using Microsoft.Win32;
using ZidWindowsApps;

/// <summary>Pengujian layanan tanpa UI: force kill dan pencarian leftover memakai fixture terisolasi.</summary>
static partial class Review
{
    static void CheckServices()
    {
        CheckCommandLines();
        CheckForceKill();
        CheckLeftovers();
        CheckModesAndCascade();
        CheckSystemFoldersAndBackups();
        CheckForcedUninstall();
    }

    static void CheckCommandLines()
    {
        // "<tmp>\Zid.exe" sengaja dibuat: urutan lama (prefix terpendek dulu) akan memilihnya sebagai uninstaller.
        var root = Path.Combine(Path.GetTempPath(), "ZidWindowsApps-cmd-" + Guid.NewGuid().ToString("N"));
        var real = Path.Combine(root, "Zid App", "sub dir", "unins000.exe");
        var hijack = Path.Combine(root, "Zid.exe");
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(real)!);
            File.WriteAllText(real, "");
            File.WriteAllText(hijack, "");
            var (file, args) = InstalledAppsService.SplitCommandLine(real + " /S /norestart");
            Assert(file.Equals(real, StringComparison.OrdinalIgnoreCase) && args == "/S /norestart", "Unquoted path memilih " + file);
            var quoted = InstalledAppsService.SplitCommandLine("\"" + real + "\" /S");
            Assert(quoted.File.Equals(real, StringComparison.OrdinalIgnoreCase) && quoted.Args == "/S", "Quoted path");
            Assert(InstalledAppsService.SplitCommandLine("MsiExec.exe /I{11111111-2222-3333-4444-555555555555}").Args.StartsWith("/X"), "MsiExec /I menjadi /X");
            Assert(CommandLine.Executable("\"C:\\Program Files\\App\\app.exe\" --tray") == @"C:\Program Files\App\app.exe" &&
                   CommandLine.Executable(@"C:\Program Files\App\svc.exe -k run") == @"C:\Program Files\App\svc.exe" &&
                   CommandLine.Executable("app.exe") == "", "CommandLine.Executable");
            Console.WriteLine("PASS command line: prefix terpanjang, kutip, MsiExec /X, exe dari perintah");
        }
        finally { Directory.Delete(root, true); }
    }

    static Process StartFixtureProcess(string exe) =>
        Process.Start(new ProcessStartInfo(exe, "-n 120 127.0.0.1") { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true })!;

    static void CheckForceKill()
    {
        var root = Path.Combine(Path.GetTempPath(), "ZidWindowsApps-kill-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var exe = Path.Combine(root, "zidkillfixture.exe");
        File.Copy(Path.Combine(Environment.SystemDirectory, "PING.EXE"), exe);
        try
        {
            using (var p = StartFixtureProcess(exe))
            {
                var info = new ProcessInfo { Id = p.Id, Name = p.ProcessName, StartTime = p.StartTime, Path = exe };
                var clock = Stopwatch.StartNew();
                ProcessService.Kill(info, false);
                Assert(p.WaitForExit(1000) && clock.Elapsed.TotalSeconds < 5, "Force kill satu proses");
            }
            using (var p = StartFixtureProcess(exe))
            {
                var failed = ProcessService.KillProcessesUnder(new[] { root });
                Assert(failed.Count == 0 && p.WaitForExit(5000), "Force kill proses dari folder instalasi: " + string.Join("; ", failed));
            }
            Console.WriteLine("PASS force kill (Kill tanpa CloseMainWindow, KillProcessesUnder)");
        }
        finally
        {
            for (int i = 0; i < 20 && Directory.Exists(root); i++)
            {
                try { Directory.Delete(root, true); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { System.Threading.Thread.Sleep(250); }
            }
        }
    }

    static void CheckLeftovers()
    {
        var tag = "Zlf" + Guid.NewGuid().ToString("N")[..6];
        var product = tag + " Studio";
        var publisher = tag + "Corp";
        var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        var roaming = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        var install = Path.Combine(local, "Programs", product);
        var appData = Path.Combine(roaming, product);
        var publisherDir = Path.Combine(local, publisher);
        var productData = Path.Combine(publisherDir, product);
        var decoy = Path.Combine(publisherDir, "OtherProduct");
        var junction = Path.Combine(local, product + " Cache");
        var junctionTarget = Path.Combine(Path.GetTempPath(), "ZidWindowsApps-junction-" + tag);
        var shortcut = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Programs), product + ".lnk");
        var regKey = @"Software\" + publisher + @"\" + product;
        const string run = @"Software\Microsoft\Windows\CurrentVersion\Run";
        var exe = Path.Combine(install, tag.ToLowerInvariant() + "studio.exe");

        try
        {
            foreach (var dir in new[] { install, appData, productData, decoy, junctionTarget }) Directory.CreateDirectory(dir);
            File.Copy(Path.Combine(Environment.SystemDirectory, "PING.EXE"), exe);
            File.WriteAllText(Path.Combine(decoy, "keep.txt"), "milik aplikasi lain");
            Assert(SystemTool.Run("cmd.exe", 10000, "/c", "mklink", "/J", junction, junctionTarget).Code == 0, "Junction fixture");
            using (var key = Registry.CurrentUser.CreateSubKey(regKey)) key.SetValue("InstallDir", install);
            using (var key = Registry.CurrentUser.CreateSubKey(run)) key.SetValue(tag + "Studio", "\"" + exe + "\" --tray");
            var ps = PowerShellService.Run($"$s=(New-Object -ComObject WScript.Shell).CreateShortcut({PowerShellService.Quote(shortcut)}); $s.TargetPath={PowerShellService.Quote(exe)}; $s.Save()", 60);
            Assert(ps.Success && File.Exists(shortcut), "Shortcut fixture: " + ps.Combined);
            Assert(LeftoverService.ShortcutTarget(shortcut).Equals(exe, StringComparison.OrdinalIgnoreCase), "Target shortcut terbaca");

            var app = new InstalledApp
            {
                Name = product + " 2.1 (x64)",
                Publisher = publisher + " Inc.",
                Version = "2.1",
                InstallLocation = install,
                UninstallString = "\"" + Path.Combine(install, "unins000.exe") + "\"",
                RegistryView = "HKCU",
                RegistrySubKey = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\" + tag,
            };
            Assert(LeftoverService.NormalizeName(app.Name) == product, "Normalisasi nama: " + LeftoverService.NormalizeName(app.Name));
            LeftoverService.CaptureFingerprint(app);
            Directory.Delete(install, true);   // seolah-olah uninstaller sudah menghapus folder instalasi

            var found = LeftoverService.Find(app, Array.Empty<string>(), Array.Empty<InstalledApp>());
            LeftoverItem? Item(LeftoverKind kind, string target, string value = "") =>
                found.FirstOrDefault(i => i.Kind == kind && i.Target.Equals(target, StringComparison.OrdinalIgnoreCase) && i.ValueName == value);
            void High(LeftoverItem? item, string what) =>
                Assert(item != null && item.Confidence == LeftoverConfidence.Tinggi && item.Selected, what + " harus Tinggi dan tercentang. Hasil: " + string.Join(" | ", found.Select(f => f.Display + " " + f.Score)));

            High(Item(LeftoverKind.Folder, appData), "Folder Roaming");
            High(Item(LeftoverKind.Folder, productData), "Folder Publisher\\Produk");
            High(Item(LeftoverKind.RegistryKey, regKey), "Key HKCU Software\\Publisher\\Produk");
            High(Item(LeftoverKind.RegistryValue, run, tag + "Studio"), "Value Run");
            High(Item(LeftoverKind.File, shortcut), "Shortcut Start Menu");
            Assert(found.All(i => !i.Target.StartsWith(decoy, StringComparison.OrdinalIgnoreCase)), "Folder pengecoh ikut terdeteksi");
            Assert(Item(LeftoverKind.Folder, publisherDir) == null, "Folder publisher yang masih berisi aplikasi lain diusulkan");
            Assert(found.All(i => !i.Target.Equals(junction, StringComparison.OrdinalIgnoreCase)), "Junction ikut diusulkan");
            Assert(found.Where(i => i.Kind is LeftoverKind.Folder or LeftoverKind.File).All(i => !PathGuard.IsProtected(i.Target)), "Folder wadah diusulkan");

            foreach (var item in found.Where(i => i.Selected))
                Assert(LeftoverService.TryRemove(item, out var error), "Hapus " + item.Display + ": " + error);
            Assert(!Directory.Exists(appData) && !Directory.Exists(productData) && !File.Exists(shortcut), "File leftover masih ada");
            using (var key = Registry.CurrentUser.OpenSubKey(regKey)) Assert(key == null, "Key leftover masih ada");
            using (var key = Registry.CurrentUser.OpenSubKey(run)) Assert(key?.GetValue(tag + "Studio") == null, "Value Run masih ada");
            Assert(Directory.Exists(decoy) && Directory.Exists(junctionTarget), "Data aplikasi lain ikut terhapus");

            Assert(LeftoverService.IsDeletableKey(@"Software\Vendor\App") && LeftoverService.IsDeletableKey(@"Software\WOW6432Node\Vendor") &&
                   LeftoverService.IsDeletableKey(@"Software\Microsoft\Windows\CurrentVersion\App Paths\app.exe"), "Key yang diizinkan");
            Assert(!LeftoverService.IsDeletableKey(@"Software\Microsoft") && !LeftoverService.IsDeletableKey(@"Software\Microsoft\Windows\CurrentVersion\Run") &&
                   !LeftoverService.IsDeletableKey(@"Software\Classes") && !LeftoverService.IsDeletableKey(@"Software\WOW6432Node\Microsoft") &&
                   !LeftoverService.IsDeletableKey(@"Software") && !LeftoverService.IsDeletableKey(@"SYSTEM\CurrentControlSet\Services\x"), "Key terlindungi");
            Console.WriteLine("PASS leftover: Roaming, Publisher\\Produk, registry, Run, shortcut terdeteksi Tinggi; pengecoh, junction dan folder wadah dilewati; penghapusan + cadangan");
        }
        finally
        {
            if (Directory.Exists(junction)) Directory.Delete(junction, false);   // hanya link-nya, bukan isi target
            foreach (var dir in new[] { install, appData, publisherDir, junctionTarget })
                if (Directory.Exists(dir)) Directory.Delete(dir, true);
            if (File.Exists(shortcut)) File.Delete(shortcut);
            Registry.CurrentUser.DeleteSubKeyTree(@"Software\" + publisher, false);
            using (var key = Registry.CurrentUser.OpenSubKey(run, true)) key?.DeleteValue(tag + "Studio", false);
            if (Directory.Exists(AppPaths.RegistryBackupDirectory))
                foreach (var file in Directory.GetFiles(AppPaths.RegistryBackupDirectory, "*" + tag + "*")) File.Delete(file);
        }
    }
}
