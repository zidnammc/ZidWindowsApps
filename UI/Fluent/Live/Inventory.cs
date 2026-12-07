using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;

namespace ZidWindowsApps.Fluent;

internal sealed partial class LiveWindow
{
    private LastCleanup? lastCleanup = CleanupHistory.Load();
    private bool showSystem, includeBrowser = true, includeDownloads;
    private string processQuery = "", processOrder = "RAM Tertinggi", startupQuery = "", startupFilter = "Semua", appQuery = "", appFilter = "Semua";
    private InstalledApp? inspected, removedApp;
    private bool showRemoved;
    private List<LeftoverItem> leftovers = new();
    private UIElement Processes()
    {
        var table = Table("Daftar proses", ("Nama proses", "Name", 175), ("PID", "Id", 65), ("CPU %", "Cpu", 74), ("Memori (RAM)", "Memory", 105), ("Status", "Classification", 110), ("Publisher", "Publisher", 165), ("Lokasi", "Path", 360));
        table.Columns[3].SortMemberPath = "MemoryBytes";
        var query = SearchBox("Nama, PID, publisher", processQuery);
        var count = Label("", 12, false, "Muted");
        bool Allowed(ProcessInfo p) => p.Id != Environment.ProcessId && !p.IsSystem && !ProcessService.IsCritical(p) && p.StartTime.HasValue;
        void Filter()
        {
            var selected = table.SelectedItem as ProcessInfo;
            var list = processes.Where(p => (showSystem || !p.IsSystem) && Matches(p.Name + " " + p.Id + " " + p.Publisher + " " + p.Path, processQuery));
            var rows = (processOrder switch
            {
                "CPU Tertinggi" => list.OrderByDescending(p => p.Cpu),
                "Nama (A-Z)" => list.OrderBy(p => p.Name),
                _ => list.OrderByDescending(p => p.MemoryBytes)
            }).ToList();
            table.ItemsSource = rows;
            table.SelectedItem = rows.FirstOrDefault(p => p.Id == selected?.Id && p.StartTime == selected.StartTime);
            count.Text = rows.Count + " proses ditampilkan";
        }

        void Stop(bool tree)
        {
            if (table.SelectedItem is not ProcessInfo proc || !Allowed(proc))
                return;
            ConfirmWork(tree ? "Hentikan Process Tree?" : "Hentikan Proses?", proc.Name + " · PID " + proc.Id + (tree ? " beserta seluruh subproses" : "") + " akan dihentikan paksa (force kill). Data yang belum disimpan akan hilang.", "Hentikan", async (_, _) =>
            {
                try
                {
                    await Task.Run(() => ProcessService.Kill(proc, tree));
                    return proc.Name + " dihentikan paksa.";
                }
                finally
                {
                    // Berhasil atau gagal, tampilkan proses yang berjalan saat ini.
                    try
                    {
                        await ReloadProcesses();
                    }
                    catch
                    {
                        ready.Remove("processes");
                    }
                }
            });
        }

        var stop = ActionButton("Hentikan Proses", () => Stop(false), "danger");
        var tree = ActionButton("Hentikan Process Tree", () => Stop(true), "danger");
        Button? refresh = null;
        refresh = ActionButton("Refresh", async () =>
        {
            refresh!.IsEnabled = false;
            try
            {
                await ReloadProcesses();
                updateProcesses?.Invoke();
            }
            catch (Exception ex)
            {
                Notify("Daftar proses tidak dapat dibaca: " + ex.Message);
            }
            finally
            {
                refresh.IsEnabled = true;
            }
        });
        stop.IsEnabled = tree.IsEnabled = false;
        table.SelectionChanged += (_, _) => stop.IsEnabled = tree.IsEnabled = table.SelectedItem is ProcessInfo p && Allowed(p);
        table.PreviewKeyDown += (_, e) =>
        {
            if (e.Key == Key.Delete && stop.IsEnabled)
            {
                Stop(false);
                e.Handled = true;
            }
        };
        updateProcesses = Filter;
        Filter();
        query.TextChanged += (_, _) =>
        {
            processQuery = query.Text;
            Filter();
        };
        return Framed(Card(Stack(Row(SearchField("Cari proses", query), Check("Tampilkan proses sistem", showSystem, v =>
        {
            showSystem = v;
            Filter();
        }), Segments(new[] { "RAM Tertinggi", "CPU Tertinggi", "Nama (A-Z)" }, processOrder, v =>
        {
            processOrder = v;
            Filter();
        })), Row(refresh, stop, tree))), Card(table), count);
    }

    private async Task ScanLeftovers(InstalledApp app)
    {
        var excluded = App.Settings.ExcludedPaths.ToList();
        var installed = apps.ToList();
        leftovers = await Task.Run(() => LeftoverService.Find(app, excluded, installed));
    }

    private string LeftoverSummary() => leftovers.Count == 0
        ? "Tidak ditemukan sisa yang terkait aplikasi ini."
        : leftovers.Count + " kandidat leftover ditemukan, " + leftovers.Count(i => i.Selected) + " berkeyakinan tinggi sudah dicentang.";

    private async Task ReloadProcesses()
    {
        var rows = await Task.Run(() => ProcessService.GetProcesses(true));
        processes = rows;
        processCount = rows.Count;
    }

    private UIElement Startup()
    {
        var table = Table("Daftar auto-start", ("Nama item", "Name", 210), ("Lokasi startup", "Location", 145), ("Perintah / Executable", "Command", 500));
        table.SelectionMode = DataGridSelectionMode.Extended;
        var query = SearchBox("Nama startup atau lokasi", startupQuery);
        void Filter() => table.ItemsSource = startup.Where(s => (startupFilter == "Semua" || s.StatusText == startupFilter) && Matches(s.Name + " " + s.Location, startupQuery)).ToList();
        void Change(IEnumerable<StartupItem> selection, bool enable)
        {
            var targets = selection.Where(s => s.IsEnabled != enable).ToList();
            if (targets.Count == 0)
            {
                Notify("Pilih item dengan status yang sesuai.");
                return;
            }

            if (!AdminMode && targets.Any(i => i.IsMachineWide || i.Kind == StartupKind.WindowsService))
            {
                RequestAdmin();
                return;
            }

            string verb = enable ? "Aktifkan" : "Nonaktifkan";
            ConfirmWork(verb + " auto-start?", string.Join(", ", targets.Take(4).Select(x => x.Name)) + " · " + targets.Count + " item. Perubahan layanan memengaruhi startup Windows.", verb, async (_, _) =>
            {
                var failures = new List<string>();
                await Task.Run(() =>
                {
                    foreach (var s in targets)
                        try
                        {
                            StartupService.SetEnabled(s, enable);
                        }
                        catch (Exception ex)
                        {
                            failures.Add(s.Name + ": " + ex.Message);
                        }
                });
                ready.Remove("autostart");
                return (targets.Count - failures.Count) + " item diperbarui." + (failures.Count > 0 ? " Gagal: " + string.Join("; ", failures.Take(3)) : "");
            });
        }

        var factory = new FrameworkElementFactory(typeof(CheckBox));
        factory.SetValue(StyleProperty, FindResource("Switch"));
        factory.SetBinding(CheckBox.IsCheckedProperty, new Binding("IsEnabled") { Mode = BindingMode.OneWay });
        factory.SetBinding(ContentControl.ContentProperty, new Binding("StatusText"));
        factory.SetBinding(AutomationProperties.NameProperty, new Binding("Name"));
        factory.AddHandler(CheckBox.ClickEvent, new RoutedEventHandler((s, _) =>
        {
            var b = (CheckBox)s;
            if (b.DataContext is StartupItem i)
            {
                b.GetBindingExpression(CheckBox.IsCheckedProperty)?.UpdateTarget();
                Change(new[] { i }, !i.IsEnabled);
            }
        }));
        table.Columns.Insert(0, new DataGridTemplateColumn { Header = "Status", Width = 115, CellTemplate = new DataTemplate { VisualTree = factory } });
        Filter();
        query.TextChanged += (_, _) =>
        {
            startupQuery = query.Text;
            Filter();
        };
        return Framed(Card(Stack(Row(Segments(new[] { "Semua", "Aktif", "Nonaktif" }, startupFilter, v =>
        {
            startupFilter = v;
            Filter();
        }), SearchField("Cari", query)), Label("Menonaktifkan item mempertahankan entri agar dapat diaktifkan kembali.", 12, false, "Muted"))), Card(table), Row(ActionButton("Aktifkan pilihan", () => Change(table.SelectedItems.Cast<StartupItem>(), true)), ActionButton("Nonaktifkan pilihan", () => Change(table.SelectedItems.Cast<StartupItem>(), false))));
    }

    private UIElement AppsPage()
    {
        var table = Table("Aplikasi terpasang", ("Aplikasi", "Name", 190), ("Tipe", "TypeText", 75), ("Versi", "Version", 115), ("Publisher", "Publisher", 180));
        var query = SearchBox("Nama aplikasi atau publisher", appQuery);
        var pane = new ContentControl();
        void Detail()
        {
            var app = showRemoved ? removedApp : inspected;
            if (app == null)
            {
                pane.Content = Card(Label("Pilih aplikasi untuk melihat detail."));
                return;
            }

            var details = Stack(Label(app.TypeText, 12, true, "Accent"), Label(app.Name, 20, true), Label(app.Publisher + " · " + app.Version), Label(app.InstallLocation, 12, false, "Muted"));
            if (app.SizeBytes.HasValue || app.InstallDate.Length > 0)
                details.Children.Add(Label(string.Join(" · ", new[] { app.SizeBytes.HasValue ? Format.Bytes(app.SizeBytes.Value) : "", app.InstallDate }.Where(x => x.Length > 0)), 12, false, "Muted"));
            if (!showRemoved)
            {
                var uninstall = ActionButton("Uninstall Aplikasi", () => ConfirmWork("Uninstall " + app.Name + "?", app.IsStoreApp ? (AdminMode ? "Paket Store ini akan dihapus untuk semua pengguna." : "Paket Store ini akan dihapus untuk pengguna saat ini.") : "Semua proses dari folder instalasi akan dihentikan paksa (force kill), data yang belum disimpan akan hilang. Setelah itu uninstaller resmi dijalankan.", "Mulai Uninstall", async (_, _) =>
                {
                    var outcome = await Task.Run(() => InstalledAppsService.UninstallFully(app));
                    ready.Remove("uninstaller");
                    if (!outcome.Removed)
                        return outcome.Message;

                    removedApp = app;
                    showRemoved = true;
                    inspected = null;
                    // Langsung pindai sisa aplikasi, seperti uninstaller pada umumnya setelah uninstaller bawaan selesai.
                    try
                    {
                        await ScanLeftovers(app);
                        return outcome.Message + " " + LeftoverSummary();
                    }
                    catch (Exception ex)
                    {
                        leftovers.Clear();
                        return outcome.Message + " Pemindaian leftover gagal: " + ex.Message;
                    }
                }), "danger");
                uninstall.IsEnabled = !app.Name.Contains("ZidWindowsApps", StringComparison.OrdinalIgnoreCase) && (string.IsNullOrWhiteSpace(app.InstallLocation) || !PathGuard.IsUnder(AppContext.BaseDirectory, app.InstallLocation));
                details.Children.Add(uninstall);
                details.Children.Add(Label("Pencarian leftover tersedia setelah uninstall selesai.", 12, false, "Muted"));
            }
            else
            {
                details.Children.Add(Label("Sisa file & registry", 16, true));
                details.Children.Add(ActionButton("Pindai leftover", () => _ = Work("Mencari leftover", async (_, _) =>
                {
                    await ScanLeftovers(app);
                    return LeftoverSummary();
                })));
                if (leftovers.Count > 0)
                    details.Children.Add(Label("Tinggi = terhubung jelas dengan aplikasi ini (otomatis dicentang). Periksa item Sedang dan Rendah sebelum mencentangnya.", 12, false, "Muted"));
                var remove = ActionButton("Hapus leftover terpilih", () =>
                {
                    var chosen = leftovers.Where(i => i.Selected).ToList();
                    var kinds = string.Join(", ", chosen.GroupBy(i => i.KindText).Select(g => g.Count() + " " + g.Key.ToLowerInvariant()));
                    ConfirmWork("Hapus leftover terpilih?", chosen.Count + " item milik " + app.Name + " (" + kinds + "). File/folder masuk Recycle Bin; registry, task dan service dicadangkan ke " + AppPaths.RegistryBackupDirectory + ".", "Hapus", async (_, _) =>
                    {
                        var succeeded = new List<LeftoverItem>();
                        var failures = new List<string>();
                        await Task.Run(() =>
                        {
                            foreach (var item in chosen)
                                if (LeftoverService.TryRemove(item, out var err))
                                    succeeded.Add(item);
                                else
                                    failures.Add(item.Location + ": " + err);
                        });
                        leftovers.RemoveAll(succeeded.Contains);
                        return succeeded.Count + " dihapus, " + failures.Count + " gagal. " + failures.FirstOrDefault();
                    });
                }, "danger");
                remove.IsEnabled = leftovers.Any(i => i.Selected);
                foreach (var item in leftovers)
                {
                    var b = Check("", item.Selected, v =>
                    {
                        item.Selected = v;
                        remove.IsEnabled = leftovers.Any(i => i.Selected);
                    });
                    b.Content = Stack(Label(item.Display, 12), Label(item.Reason, 11, false, "Muted"));
                    details.Children.Add(b);
                }

                details.Children.Add(remove);
            }

            pane.Content = Card(Scroll(details));
        }

        void Filter()
        {
            var rows = apps.Where(a => (appFilter == "Semua" || a.TypeText == appFilter) && Matches(a.Name + " " + a.Publisher, appQuery)).ToList();
            var next = rows.Contains(inspected!) ? inspected : rows.FirstOrDefault();
            bool wasRemoved = showRemoved;
            table.ItemsSource = rows;
            table.SelectedItem = wasRemoved ? null : next;
            inspected = next;
            showRemoved = wasRemoved;
            Detail();
        }

        table.SelectionChanged += (_, _) =>
        {
            if (table.SelectedItem is InstalledApp app)
            {
                inspected = app;
                showRemoved = false;
                Detail();
            }
        };
        Filter();
        query.TextChanged += (_, _) =>
        {
            appQuery = query.Text;
            Filter();
        };
        var bar = Row(SearchField("Cari aplikasi", query), Segments(new[] { "Semua", "Desktop", "Store" }, appFilter, v =>
        {
            appFilter = v;
            Filter();
        }));
        if (removedApp != null)
            bar.Children.Add(ActionButton("Leftover uninstall terakhir", () =>
            {
                showRemoved = true;
                table.SelectedItem = null;
                Detail();
            }));
        return Framed(Card(bar), Split(Card(table), pane));
    }

    private void ScanCache() => _ = Work("Memindai kategori pembersihan", async (ct, _) =>
    {
        cache = await Task.Run(() => new CleanupService(App.Settings).Scan(includeBrowser, includeDownloads, ct));
        scanned = true;
        return cache.Count + " kategori ditemukan.";
    }, true);
    private UIElement Cleanup()
    {
        var table = Table("Kategori pembersihan", ("Kategori", "Category", 215), ("File", "FileCount", 75), ("Ukuran", "SizeText", 95), ("Lokasi", "Path", 450));
        var total = Label("", 14, true);
        var clean = ActionButton("Kirim Terpilih ke Recycle Bin", () =>
        {
            var rows = cache.Where(x => x.Selected).ToList();
            if (rows.Count == 0)
                return;
            ConfirmWork("Kirim file terpilih ke Recycle Bin?", rows.Sum(x => x.FileCount) + " file · " + Format.Bytes(rows.Sum(x => x.Size)) + ". " + (rows.Any(r => r.RequiresIndividualSelection) ? "Termasuk Downloads. " : "") + "Tutup browser sebelum membersihkan cache.", "Kirim Terpilih", async (ct, progress) =>
            {
                try
                {
                    var result = await Task.Run(() => new CleanupService(App.Settings).Delete(rows, false, progress, ct));
                    return $"{result.Deleted} file dipindahkan ({Format.Bytes(result.FreedBytes)}), {result.Skipped} dilewati, {result.Failed} gagal.";
                }
                finally
                {
                    cache.Clear();
                    scanned = false;
                    lastCleanup = CleanupHistory.Load();
                    MeasureTelemetry();
                }
            });
        }, "primary");
        var selectAll = new CheckBox
        {
            Content = "Semua",
            ToolTip = "Pilih kategori otomatis. Centang file Downloads satu per satu."
        };
        void Total()
        {
            var rows = cache.Where(x => x.Selected).ToList();
            total.Text = "Terpilih · " + Format.Bytes(rows.Sum(x => x.Size));
            clean.IsEnabled = rows.Count > 0;
            var eligible = cache.Where(item => !item.RequiresIndividualSelection).ToList();
            selectAll.IsEnabled = eligible.Count > 0 || rows.Count > 0;
            selectAll.IsChecked = rows.Count == 0 ? false : eligible.All(item => item.Selected) ? true : null;
        }

        selectAll.Click += (_, _) =>
        {
            bool select = selectAll.IsChecked == true;
            foreach (var item in cache)
            {
                if (!select || !item.RequiresIndividualSelection)
                    item.Selected = select;
            }
            Total();
        };
        var box = new FrameworkElementFactory(typeof(CheckBox));
        box.SetBinding(CheckBox.IsCheckedProperty, new Binding("Selected") { Mode = BindingMode.TwoWay, UpdateSourceTrigger = UpdateSourceTrigger.PropertyChanged });
        box.SetBinding(AutomationProperties.NameProperty, new Binding("Category"));
        box.AddHandler(CheckBox.ClickEvent, new RoutedEventHandler((_, _) => Total()));
        table.Columns.Insert(0, new DataGridTemplateColumn { Header = selectAll, Width = 86, CellTemplate = new DataTemplate { VisualTree = box } });
        table.ItemsSource = cache;
        Total();
        void Reset()
        {
            scanned = false;
            cache = new();
            Render();
        }

        var header = Card(Stack(Label(scanned ? Format.Bytes(cache.Sum(x => x.Size)) + " siap diperiksa" : "Belum dipindai", 21, true), Label(!scanned && lastCleanup != null ? "Pembersihan terakhir · " + LastCleanupText(lastCleanup) : "Centang kategori yang ingin dipindahkan ke Recycle Bin.", 13, false, "Muted"), Row(Check("Cache browser", includeBrowser, v =>
        {
            includeBrowser = v;
            Reset();
        }), Check("Analisis Downloads (>30 hari)", includeDownloads, v =>
        {
            includeDownloads = v;
            Reset();
        }), ActionButton("Scan Aman", ScanCache))));
        var footer = Stack(Row(total, clean, ActionButton("Cari file duplikat", () => Navigate("tools"))));
        footer.Children.Add(Row(Label("Ruang disk bertambah setelah Recycle Bin dikosongkan.", 12, false, "Muted"), ActionButton("Kosongkan Recycle Bin (" + drive + ")", EmptyRecycleBin, "danger")));
        return Framed(header, scanned ? Card(table) : Card(Label("Pilih Scan Aman untuk membaca ukuran file.", 14, false, "Muted")), Card(footer));
    }

    private static string LastCleanupText(LastCleanup last) => Format.Bytes(last.Bytes) + " · " + last.Files + " file · " + last.When.ToString("d MMM yyyy HH:mm") + (last.Scheduled ? " (terjadwal)" : "");

    private void EmptyRecycleBin()
    {
        (long Items, long Bytes) info;
        try
        {
            info = RecycleBinService.ReadSize(drive);
        }
        catch (Exception ex)
        {
            Notify("Ukuran Recycle Bin tidak dapat dibaca: " + ex.Message);
            return;
        }

        if (info.Items == 0)
        {
            Notify("Recycle Bin " + drive + " sudah kosong.");
            return;
        }

        ConfirmWork("Kosongkan Recycle Bin " + drive + "?", info.Items + " item (" + Format.Bytes(info.Bytes) + ") pada drive ini akan dihapus permanen.", "Kosongkan", async (_, _) =>
        {
            await Task.Run(() => RecycleBinService.Empty(drive));
            MeasureTelemetry();
            return "Recycle Bin " + drive + " dikosongkan · " + Format.Bytes(info.Bytes) + " dibebaskan.";
        });
    }
}
