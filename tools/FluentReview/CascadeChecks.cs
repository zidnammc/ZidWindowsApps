using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using Microsoft.Win32;
using ZidWindowsApps;

/// <summary>Mode pindai, jejak exe, ProgID, ukuran, hapus berantai, whitelist, NeedsAdmin dan file pending.</summary>
static partial class Review
{
    static void CheckModesAndCascade()
    {
        var tag = "Zlc" + Guid.NewGuid().ToString("N")[..6];
        var product = tag + " Studio";
        var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        var roaming = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        var lowRoot = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "AppData", "LocalLow");
        var programs = Environment.GetFolderPath(Environment.SpecialFolder.Programs);
        var install = Path.Combine(local, "Programs", product);
        var exe = Path.Combine(install, tag.ToLowerInvariant() + "studio.exe");
        var misc = Path.Combine(local, tag + "Misc");
        var miscProduct = Path.Combine(misc, product);
        const string muiCache = @"Software\Classes\Local Settings\Software\Microsoft\Windows\Shell\MuiCache";
        var muiValue = exe + ".FriendlyAppName";
        var progId = @"Software\Classes\" + tag + ".Document";

        // Fixture rantai
        var chainA = Path.Combine(local, tag + "CorpA");
        var chainB = Path.Combine(roaming, tag + "CorpB");
        var chainLow = Path.Combine(lowRoot, tag + "CorpL");
        var chainMenu = Path.Combine(programs, tag + "CorpC");
        var regA = @"Software\" + tag + "CorpA";
        var regB = @"Software\" + tag + "CorpB";

        try
        {
            // ---------------- mode pindai, jejak exe, ProgID, ukuran
            Directory.CreateDirectory(install);
            File.Copy(Path.Combine(Environment.SystemDirectory, "PING.EXE"), exe);
            Directory.CreateDirectory(miscProduct);
            File.WriteAllBytes(Path.Combine(miscProduct, "data.bin"), new byte[1234]);
            using (var key = Registry.CurrentUser.CreateSubKey(muiCache)) key.SetValue(muiValue, product);
            using (var key = Registry.CurrentUser.CreateSubKey(progId + @"\shell\open\command")) key.SetValue("", "\"" + exe + "\" \"%1\"");

            var app = new InstalledApp
            {
                Name = product + " 3.0",
                Publisher = "Unrelated Vendor",
                InstallLocation = install,
                RegistryView = "HKCU",
                RegistrySubKey = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\{" + Guid.NewGuid() + "}",
            };
            LeftoverService.CaptureFingerprint(app);
            Directory.Delete(install, true);

            List<LeftoverItem> Scan(LeftoverScanMode mode) => LeftoverService.Find(app, Array.Empty<string>(), Array.Empty<InstalledApp>(), mode);
            bool Has(List<LeftoverItem> found, LeftoverKind kind, string target, string value = "") =>
                found.Any(i => i.Kind == kind && i.Target.Equals(target, StringComparison.OrdinalIgnoreCase) && i.ValueName == value);
            string Dump(List<LeftoverItem> found) => string.Join(" | ", found.Select(f => f.Display + " " + f.Score));

            var safe = Scan(LeftoverScanMode.Cepat);
            var moderate = Scan(LeftoverScanMode.Standar);
            var advanced = Scan(LeftoverScanMode.Mendalam);
            Assert(!Has(safe, LeftoverKind.Folder, miscProduct) && Has(moderate, LeftoverKind.Folder, miscProduct), "Item skor 2 hanya di mode Standar ke atas: " + Dump(moderate));
            Assert(!Has(safe, LeftoverKind.RegistryValue, muiCache, muiValue) && Has(moderate, LeftoverKind.RegistryValue, muiCache, muiValue) &&
                   Has(advanced, LeftoverKind.RegistryValue, muiCache, muiValue), "Jejak MuiCache: " + Dump(moderate));
            Assert(!Has(moderate, LeftoverKind.RegistryKey, progId) && Has(advanced, LeftoverKind.RegistryKey, progId), "ProgID hanya di Mendalam: " + Dump(advanced));
            var sized = moderate.First(i => i.Kind == LeftoverKind.Folder && i.Target.Equals(miscProduct, StringComparison.OrdinalIgnoreCase));
            Assert(sized.SizeBytes == 1234 && sized.Modified.HasValue && sized.SizeText.Length > 0, "Ukuran/tanggal folder: " + sized.SizeBytes);

            var traces = advanced.Where(i => (i.Kind == LeftoverKind.RegistryValue && i.Target == muiCache) || (i.Kind == LeftoverKind.RegistryKey && i.Target == progId)).ToList();
            var traceResult = LeftoverService.RemoveAll(traces, Array.Empty<InstalledApp>(), Array.Empty<string>());
            Assert(traceResult.Failures.Count == 0, "Hapus jejak: " + string.Join("; ", traceResult.Failures));
            using (var key = Registry.CurrentUser.OpenSubKey(muiCache)) Assert(key?.GetValue(muiValue) == null && key?.GetValueNames().Length > 0, "Value MuiCache terhapus, key MuiCache tetap");
            using (var key = Registry.CurrentUser.OpenSubKey(progId)) Assert(key == null, "ProgID terhapus");
            using (var key = Registry.CurrentUser.OpenSubKey(@"Software\Classes")) Assert(key != null, "Software\\Classes tetap ada");
            Console.WriteLine("PASS mode pindai: Cepat < Standar (MuiCache) < Mendalam (ProgID), ukuran/tanggal, hapus jejak");

            // ---------------- hapus berantai
            Directory.CreateDirectory(Path.Combine(chainA, product, "Cache"));
            File.WriteAllText(Path.Combine(chainA, product, "Cache", "f.txt"), "x");
            Directory.CreateDirectory(Path.Combine(chainB, product));
            Directory.CreateDirectory(Path.Combine(chainB, "Other"));
            File.WriteAllText(Path.Combine(chainB, "Other", "keep.txt"), "milik aplikasi lain");
            Directory.CreateDirectory(Path.Combine(chainLow, product));
            File.WriteAllText(Path.Combine(chainLow, "desktop.ini"), "[.ShellClassInfo]");
            Directory.CreateDirectory(chainMenu);
            var lnk = Path.Combine(chainMenu, product + ".lnk");
            File.WriteAllText(lnk, "");
            using (var key = Registry.CurrentUser.CreateSubKey(regA + @"\" + product)) key.SetValue("Path", "x");
            using (var key = Registry.CurrentUser.CreateSubKey(regB + @"\" + product)) key.SetValue("Path", "x");
            using (var key = Registry.CurrentUser.CreateSubKey(regB)) key.SetValue("Keep", "milik aplikasi lain");

            var items = new List<LeftoverItem>
            {
                new() { Kind = LeftoverKind.Folder, Target = Path.Combine(chainA, product) },
                new() { Kind = LeftoverKind.Folder, Target = Path.Combine(chainB, product) },
                new() { Kind = LeftoverKind.Folder, Target = Path.Combine(chainLow, product) },
                new() { Kind = LeftoverKind.File, Target = lnk },
                new() { Kind = LeftoverKind.RegistryKey, Target = regA + @"\" + product },
                new() { Kind = LeftoverKind.RegistryKey, Target = regB + @"\" + product },
            };
            var result = LeftoverService.RemoveAll(items, Array.Empty<InstalledApp>(), Array.Empty<string>());
            Assert(result.Failures.Count == 0 && result.Removed.Count == items.Count, "Hapus berantai gagal: " + string.Join("; ", result.Failures));
            Assert(!Directory.Exists(chainA) && Directory.Exists(local), "Folder induk kosong ikut terhapus, akar tetap");
            Assert(Directory.Exists(chainB) && File.Exists(Path.Combine(chainB, "Other", "keep.txt")), "Folder induk yang berisi folder lain tetap ada");
            Assert(!Directory.Exists(chainLow) && Directory.Exists(lowRoot), "Folder induk yang hanya berisi desktop.ini ikut terhapus");
            Assert(!Directory.Exists(chainMenu) && Directory.Exists(programs), "Folder Start Menu kosong terhapus, Programs tetap");
            using (var key = Registry.CurrentUser.OpenSubKey(regA)) Assert(key == null, "Key induk kosong ikut terhapus");
            using (var key = Registry.CurrentUser.OpenSubKey(regB)) Assert(key?.GetValue("Keep") != null, "Key induk yang punya value tetap ada");
            Assert(result.EmptyParents.Contains(chainA, StringComparer.OrdinalIgnoreCase) && result.EmptyParents.Contains(@"HKCU\" + regA, StringComparer.OrdinalIgnoreCase) &&
                   !result.EmptyParents.Any(p => p.Equals(chainB, StringComparison.OrdinalIgnoreCase)), "Daftar induk kosong: " + string.Join(" | ", result.EmptyParents));
            Assert(Directory.GetFiles(AppPaths.RegistryBackupDirectory, "*" + tag + "CorpA*").Length >= 2, "Key induk dicadangkan sebelum dihapus");
            Console.WriteLine("PASS hapus berantai: folder/key induk kosong (termasuk desktop.ini, Start Menu) terhapus; saudara, akar dan key ber-value tetap");

            // ---------------- whitelist dan hak Admin
            Assert(LeftoverService.IsDeletableKey(progId) && LeftoverService.IsDeletableKey(@"Software\Classes\Vendor.File.1"), "ProgID aplikasi boleh dihapus");
            foreach (var protectedKey in new[] { @"Software\Classes\CLSID", @"Software\Classes\htmlfile", @"Software\Classes\.txt", @"Software\Classes\Microsoft.Foo",
                         @"Software\Classes\Applications", @"Software\Classes\Local Settings", @"Software\Classes\{1234}", @"Software\Classes\*", @"Software\Classes\AppXabc" })
                Assert(!LeftoverService.IsDeletableKey(protectedKey), "Key terlindungi: " + protectedKey);
            var programFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
            Assert(LeftoverService.NeedsAdmin(new LeftoverItem { Kind = LeftoverKind.Folder, Target = Path.Combine(programFiles, "Vendor") }) &&
                   LeftoverService.NeedsAdmin(new LeftoverItem { Kind = LeftoverKind.RegistryKey, IsHklm = true, Target = @"SOFTWARE\Vendor" }) &&
                   LeftoverService.NeedsAdmin(new LeftoverItem { Kind = LeftoverKind.Service, Target = "x" }) &&
                   !LeftoverService.NeedsAdmin(new LeftoverItem { Kind = LeftoverKind.Folder, Target = Path.Combine(local, "Vendor") }) &&
                   !LeftoverService.NeedsAdmin(new LeftoverItem { Kind = LeftoverKind.RegistryKey, Target = @"Software\Vendor" }), "NeedsAdmin");

            // ---------------- file pending untuk instance Administrator
            var hash = LeftoverService.SavePending(new PendingUninstall { Phase = PendingUninstall.PhaseLeftovers, App = app, Folders = { install }, Executables = { "zlcexe" }, Mode = LeftoverScanMode.Mendalam, Selected = { "Folder|U|x|" } });
            var pending = LeftoverService.TakePending(hash, out var notice);
            Assert(pending != null && pending.App.Name == app.Name && pending.App.RegistrySubKey == app.RegistrySubKey && pending.Mode == LeftoverScanMode.Mendalam &&
                   pending.Folders.Single() == install && pending.Selected.Single() == "Folder|U|x|" && notice.Length == 0, "Pending bolak-balik");
            Assert(!File.Exists(AppPaths.PendingUninstallFile) && LeftoverService.TakePending(hash, out _) == null, "Pending dihapus setelah dibaca");
            hash = LeftoverService.SavePending(new PendingUninstall { App = app });
            var stale = JsonSerializer.Deserialize<PendingUninstall>(File.ReadAllText(AppPaths.PendingUninstallFile))!;
            stale.CreatedUtc = DateTime.UtcNow.AddHours(-1);
            var staleBytes = JsonSerializer.SerializeToUtf8Bytes(stale);
            File.WriteAllBytes(AppPaths.PendingUninstallFile, staleBytes);
            Assert(LeftoverService.TakePending(Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(staleBytes)), out _) == null && !File.Exists(AppPaths.PendingUninstallFile), "Pending kedaluwarsa ditolak dan dihapus");
            // File diganti program lain setelah ditulis (mis. selama prompt UAC): hash dari command line tidak cocok.
            hash = LeftoverService.SavePending(new PendingUninstall { Phase = PendingUninstall.PhaseLeftovers, App = app, Folders = { install } });
            var forged = JsonSerializer.Deserialize<PendingUninstall>(File.ReadAllText(AppPaths.PendingUninstallFile))!;
            forged.Folders = new List<string> { Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "AcmeSecurity") };
            forged.Selected = new List<string> { "Folder|U|x|" };
            File.WriteAllText(AppPaths.PendingUninstallFile, JsonSerializer.Serialize(forged));
            Assert(LeftoverService.TakePending(hash, out _) == null && !File.Exists(AppPaths.PendingUninstallFile), "Pending yang diubah ditolak dan dihapus");
            LeftoverService.SavePending(new PendingUninstall { App = app });
            Assert(LeftoverService.TakePending(null, out _) == null && !File.Exists(AppPaths.PendingUninstallFile), "Pending tanpa hash ditolak");
            Console.WriteLine("PASS whitelist ProgID, NeedsAdmin, file pending (bolak-balik, sekali baca, kedaluwarsa, diubah, tanpa hash)");
        }
        finally
        {
            foreach (var dir in new[] { install, misc, chainA, chainB, chainLow, chainMenu })
                if (Directory.Exists(dir)) Directory.Delete(dir, true);
            using (var key = Registry.CurrentUser.OpenSubKey(muiCache, true)) key?.DeleteValue(muiValue, false);
            Registry.CurrentUser.DeleteSubKeyTree(progId, false);
            Registry.CurrentUser.DeleteSubKeyTree(regA, false);
            Registry.CurrentUser.DeleteSubKeyTree(regB, false);
            LeftoverService.DeletePending();
            if (Directory.Exists(AppPaths.RegistryBackupDirectory))
                foreach (var file in Directory.GetFiles(AppPaths.RegistryBackupDirectory, "*" + tag + "*")) File.Delete(file);
        }
    }
}
