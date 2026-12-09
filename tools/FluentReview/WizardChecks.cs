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

/// <summary>Wizard uninstall di UI asli: pindai, pohon registry bercentang berantai, tabel file, hapus lewat UI.</summary>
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

    static CheckBox TreeBox(Window w, string name) => Find<CheckBox>(w).First(b => b.IsVisible && AutomationProperties.GetName(b) == name);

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
        var fields = BindingFlags.Instance | BindingFlags.NonPublic;
        var type = w.GetType();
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

            // Langkah pilih mode -> pindai -> pohon registry
            Call(w, "ShowModeStep", app, "");
            Update(w);
            Assert(Showing(w, "Pindai sisa aplikasi") && Find<RadioButton>(w).Count(r => r.IsVisible) == 3, "Pilihan 3 mode pemindaian");
            Capture(w, Path.Combine(output, "wizard", "mode.png"));
            Click(Button(w, "Pindai"));
            WaitFor(w, () => Showing(w, "Sisa registry ditemukan"), "pohon registry");
            var leftovers = (List<LeftoverItem>)type.GetField("leftovers", fields)!.GetValue(w)!;
            Assert(Find<TreeView>(w).Any(t => t.IsVisible), "TreeView registry");
            Assert(Find<TextBlock>(w).Any(t => t.IsVisible && t.Text == product && t.FontWeight == FontWeights.SemiBold) &&
                   Find<TextBlock>(w).Any(t => t.IsVisible && t.Text == muiValue && t.FontWeight == FontWeights.SemiBold), "Item yang dihapus ditebalkan");

            var root = TreeBox(w, "Komputer");
            ClickBox(root, false);
            var registryItems = leftovers.Where(i => i.Kind is LeftoverKind.RegistryKey or LeftoverKind.RegistryValue or LeftoverKind.Service or LeftoverKind.ScheduledTask).ToList();
            Assert(registryItems.Count >= 2 && registryItems.All(i => !i.Selected), "Batal centang akar membatalkan semua item registry");
            ClickBox(TreeBox(w, product), true);
            Assert(leftovers.Single(i => i.Kind == LeftoverKind.RegistryKey && i.Target == regKey).Selected && root.IsChecked == null, "Centang satu anak membuat akar 'sebagian'");
            ClickBox(TreeBox(w, "HKEY_CURRENT_USER"), true);
            Assert(leftovers.Where(i => i.Kind is LeftoverKind.RegistryKey or LeftoverKind.RegistryValue && !i.IsHklm).All(i => i.Selected), "Centang induk mencentang semua isinya");
            Capture(w, Path.Combine(output, "wizard", "registry.png"));
            bool dark = App.Settings.DarkTheme;
            App.Settings.DarkTheme = true;
            Call(w, "SetColors");
            Capture(w, Path.Combine(output, "wizard", "registry-dark.png"));
            App.Settings.DarkTheme = dark;
            Call(w, "SetColors");

            // Hapus registry lewat UI: key, value MuiCache, dan key publisher yang menjadi kosong
            Click(Button(w, "Pilih semua"));
            Click(Button(w, "Hapus"));
            Update(w);
            Assert(Showing(w, "Konfirmasi penghapusan"), "Halaman konfirmasi");
            Click(Button(w, "Hapus"));
            WaitFor(w, () => Showing(w, "Sisa file dan folder ditemukan"), "tabel file setelah hapus registry");
            using (var key = Registry.CurrentUser.OpenSubKey(@"Software\" + publisher)) Assert(key == null, "Key produk dan key publisher yang kosong terhapus");
            using (var key = Registry.CurrentUser.OpenSubKey(muiCache)) Assert(key?.GetValue(muiValue) == null, "Value MuiCache terhapus");
            Assert(Find<TextBlock>(w).Any(t => t.IsVisible && t.Text.Contains("induk kosong ikut dihapus")), "Ringkasan menyebut induk kosong");

            // Tabel file dengan ukuran, tampilan pohon, lalu hapus
            var table = Find<DataGrid>(w).Single(g => g.IsVisible && AutomationProperties.GetName(g) == "Sisa file dan folder");
            var row = table.Items.Cast<LeftoverItem>().Single(i => i.Target.Equals(data, StringComparison.OrdinalIgnoreCase));
            Assert(row.SizeBytes == 4096 && row.SizeText.Length > 0 && row.ModifiedText.Length > 0, "Ukuran dan tanggal di tabel file");
            Capture(w, Path.Combine(output, "wizard", "files.png"));
            Click(Button(w, "Tampilan pohon"));
            Update(w);
            Assert(Find<TreeView>(w).Any(t => t.IsVisible), "Tampilan pohon file");
            Capture(w, Path.Combine(output, "wizard", "files-tree.png"));
            Click(Button(w, "Tampilan daftar"));
            Click(Button(w, "Pilih semua"));
            Click(Button(w, "Hapus"));
            Update(w);
            Click(Button(w, "Hapus"));
            WaitFor(w, () => Showing(w, "Selesai"), "langkah selesai");
            Assert(!Directory.Exists(data), "Folder sisa terhapus lewat wizard");
            Click(Button(w, "Selesai"));
            Update(w);
            Assert(!((Grid)((FrameworkElement)w.Content).FindName("Overlay")).IsVisible, "Wizard tertutup");
            Console.WriteLine("PASS wizard: 3 mode, pohon registry tebal + centang berantai, hapus registry/folder lewat UI dengan induk kosong, tabel ukuran/tanggal, tampilan pohon");
        }
        finally
        {
            foreach (var dir in new[] { install, data })
                if (Directory.Exists(dir)) Directory.Delete(dir, true);
            Registry.CurrentUser.DeleteSubKeyTree(@"Software\" + publisher, false);
            using (var key = Registry.CurrentUser.OpenSubKey(muiCache, true)) key?.DeleteValue(muiValue, false);
            if (Directory.Exists(AppPaths.RegistryBackupDirectory))
                foreach (var file in Directory.GetFiles(AppPaths.RegistryBackupDirectory, "*" + tag + "*")) File.Delete(file);
        }
    }
}
