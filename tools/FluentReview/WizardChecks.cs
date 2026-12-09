using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using Microsoft.Win32;
using ZidWindowsApps;

/// <summary>Wizard uninstall di UI asli: pindai, layar tinjau per kategori, hapus lewat UI, dan paksa uninstall.</summary>
static partial class Review
{
    static void WaitFor(Window w, Func<bool> condition, string what, int seconds = 150)
    {
        var clock = Stopwatch.StartNew();
        while (!condition() && clock.Elapsed.TotalSeconds < seconds)
        {
            Update(w);
            Thread.Sleep(100);
        }
        Assert(condition(), "Timeout: " + what);
    }

    // Judul langkah wizard (ukuran 20), bukan teks tombol yang kebetulan sama.
    static bool Showing(Window w, string text) => Find<TextBlock>(w).Any(t => t.IsVisible && t.Text == text && t.FontSize == 20);

    static CheckBox NamedBox(Window w, string name) => Find<CheckBox>(w).First(b => b.IsVisible && AutomationProperties.GetName(b) == name);

    // Ringkasan hasil pembersihan ("3 dihapus, ..."), bukan teks keterangan yang kebetulan memuat kata "dihapus".
    static bool Cleaned(Window w) => Find<TextBlock>(w).Any(t => t.IsVisible && System.Text.RegularExpressions.Regex.IsMatch(t.Text, @"^\d+ dihapus"));

    static void ClickBox(CheckBox box, bool value)
    {
        box.IsChecked = value;
        box.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
    }

    static void CheckWizard(Window w, string output)
    {
        var tag = "Zlw" + Guid.NewGuid().ToString("N")[..6];
        var product = tag + " Studio";
        var publisher = tag + "Corp";
        var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        var roaming = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        var install = Path.Combine(local, "Programs", product);
        var exe = Path.Combine(install, tag.ToLowerInvariant() + "studio.exe");
        var data = Path.Combine(roaming, product);
        var regKey = @"Software\" + publisher + @"\" + product;
        const string muiCache = @"Software\Classes\Local Settings\Software\Microsoft\Windows\Shell\MuiCache";
        var muiValue = exe + ".FriendlyAppName";
        var forcedTag = "Zlx" + Guid.NewGuid().ToString("N")[..6];
        var forcedInstall = Path.Combine(local, "Programs", forcedTag + " Tool");
        string? forcedEntry = null;
        var type = w.GetType();
        var fields = BindingFlags.Instance | BindingFlags.NonPublic;
        try
        {
            Directory.CreateDirectory(install);
            File.Copy(Path.Combine(Environment.SystemDirectory, "PING.EXE"), exe);
            Directory.CreateDirectory(Path.Combine(data, "Cache"));
            File.WriteAllBytes(Path.Combine(data, "Cache", "data.bin"), new byte[4096]);
            using (var key = Registry.CurrentUser.CreateSubKey(regKey)) key.SetValue("InstallDir", install);
            using (var key = Registry.CurrentUser.CreateSubKey(muiCache)) key.SetValue(muiValue, product);
            var app = new InstalledApp
            {
                Name = product + " 1.0",
                Publisher = publisher + " Inc.",
                InstallLocation = install,
                RegistryView = "HKCU",
                RegistrySubKey = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\{" + Guid.NewGuid() + "}",
            };
            LeftoverService.CaptureFingerprint(app);
            Directory.Delete(install, true);

            // Pilih kedalaman pindai -> layar tinjau
            Call(w, "ShowModeStep", app, "");
            Update(w);
            Assert(Showing(w, "Pindai sisa aplikasi") && Find<Button>(w).Count(b => b.IsVisible && AutomationProperties.GetName(b) is "Cepat" or "Standar" or "Mendalam") == 3, "Tiga kartu kedalaman pindai");
            Capture(w, Path.Combine(output, "wizard", "mode.png"));
            Click(Button(w, "Pindai"));
            WaitFor(w, () => Showing(w, "Tinjau sisa aplikasi"), "layar tinjau");
            var leftovers = (List<LeftoverItem>)type.GetField("leftovers", fields)!.GetValue(w)!;
            Assert(Find<TreeView>(w).All(t => !t.IsVisible), "Layar tinjau tidak memakai pohon registry");
            Assert(Find<Button>(w).Any(b => b.IsVisible && (b.Content as string)?.StartsWith("Registry (") == true) &&
                   Find<Button>(w).Any(b => b.IsVisible && (b.Content as string)?.StartsWith("Folder & file (") == true), "Navigasi kategori");

            var registry = NamedBox(w, "Registry");
            var registryItems = leftovers.Where(i => i.Kind is LeftoverKind.RegistryKey or LeftoverKind.RegistryValue).ToList();
            ClickBox(registry, false);
            Assert(registryItems.Count >= 2 && registryItems.All(i => !i.Selected), "Batal centang kelompok membatalkan semua isinya");
            ClickBox(NamedBox(w, @"HKCU\" + regKey), true);
            Assert(registryItems.Single(i => i.Kind == LeftoverKind.RegistryKey && i.Target == regKey).Selected && registry.IsChecked == null, "Satu item membuat kelompok 'sebagian'");
            ClickBox(registry, true);
            Assert(registryItems.All(i => i.Selected), "Centang kelompok mencentang semua isinya");
            Capture(w, Path.Combine(output, "wizard", "review.png"));
            var dark = App.Settings.DarkTheme;
            App.Settings.DarkTheme = true;
            Call(w, "SetColors");
            Capture(w, Path.Combine(output, "wizard", "review-dark.png"));
            App.Settings.DarkTheme = dark;
            Call(w, "SetColors");

            // Bersihkan semua lewat UI
            Click(Button(w, "Pilih semua"));
            Click(Button(w, "Bersihkan terpilih"));
            Update(w);
            Assert(Showing(w, "Konfirmasi penghapusan"), "Halaman konfirmasi");
            Click(Button(w, "Hapus"));
            WaitFor(w, () => Cleaned(w), "hasil pembersihan");
            using (var key = Registry.CurrentUser.OpenSubKey(@"Software\" + publisher)) Assert(key == null, "Key produk dan key publisher yang kosong terhapus");
            using (var key = Registry.CurrentUser.OpenSubKey(muiCache)) Assert(key?.GetValue(muiValue) == null, "Value MuiCache terhapus");
            Assert(!Directory.Exists(data), "Folder sisa terhapus lewat wizard");
            Capture(w, Path.Combine(output, "wizard", "done.png"));
            Click(Button(w, Showing(w, "Selesai") ? "Tutup" : "Selesai"));
            Update(w);

            // Paksa uninstall lewat UI: entri tanpa uninstaller
            forcedEntry = CreateBrokenEntry(forcedTag, forcedInstall);
            var broken = InstalledAppsService.GetInstalledApps().First(a => a.Name == forcedTag + " Portable Tool");
            Call(w, "StartUninstallWizard", broken);
            Update(w);
            Assert(Showing(w, "Paksa uninstall"), "Aplikasi tanpa uninstaller langsung ke paksa uninstall");
            Capture(w, Path.Combine(output, "wizard", "forced.png"));
            Click(Button(w, "Mulai paksa uninstall"));
            WaitFor(w, () => Showing(w, "Pindai sisa aplikasi"), "pilih kedalaman setelah paksa uninstall");
            Click(Button(w, "Pindai"));
            WaitFor(w, () => Showing(w, "Tinjau sisa aplikasi"), "layar tinjau paksa uninstall");
            Click(Button(w, "Pilih yang Tinggi"));
            Click(Button(w, "Bersihkan terpilih"));
            Update(w);
            Click(Button(w, "Hapus"));
            WaitFor(w, () => Cleaned(w), "hasil paksa uninstall");
            using (var key = Registry.CurrentUser.OpenSubKey(forcedEntry)) Assert(key == null, "Entri uninstall rusak terhapus lewat UI");
            Assert(!Directory.Exists(forcedInstall), "Folder instalasi terhapus lewat paksa uninstall");
            Click(Button(w, Showing(w, "Selesai") ? "Tutup" : "Selesai"));
            Update(w);
            Assert(!((Grid)((FrameworkElement)w.Content).FindName("Overlay")).IsVisible, "Wizard tertutup");
            Console.WriteLine("PASS wizard: kartu kedalaman, layar tinjau per kategori dengan centang kelompok, hapus lewat UI + induk kosong, paksa uninstall lewat UI");
        }
        finally
        {
            foreach (var dir in new[] { install, data, forcedInstall })
                if (Directory.Exists(dir)) Directory.Delete(dir, true);
            Registry.CurrentUser.DeleteSubKeyTree(@"Software\" + publisher, false);
            if (forcedEntry != null) Registry.CurrentUser.DeleteSubKeyTree(forcedEntry, false);
            using (var key = Registry.CurrentUser.OpenSubKey(muiCache, true)) key?.DeleteValue(muiValue, false);
            if (Directory.Exists(AppPaths.RegistryBackupDirectory))
                foreach (var file in Directory.GetFiles(AppPaths.RegistryBackupDirectory, "*" + tag + "*").Concat(Directory.GetFiles(AppPaths.RegistryBackupDirectory, "*" + forcedTag + "*"))) File.Delete(file);
        }
    }
}
