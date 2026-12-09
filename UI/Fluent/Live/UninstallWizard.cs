using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Data;

namespace ZidWindowsApps.Fluent;

// Wizard uninstall ala Revo Uninstaller: analisis + uninstaller bawaan, pilih mode pindai,
// sisa registry dalam pohon bercentang berantai, lalu sisa file dan folder.
internal sealed partial class LiveWindow
{
    private LeftoverScanMode wizardMode = LeftoverScanMode.Sedang;
    private bool filesAsTree;

    private sealed class TreeNode
    {
        public string Name = "", Path = "";
        public LeftoverItem? Item;
        public readonly List<TreeNode> Children = new();
        public CheckBox? Box;
        public IEnumerable<LeftoverItem> Items() => (Item == null ? Enumerable.Empty<LeftoverItem>() : new[] { Item }).Concat(Children.SelectMany(c => c.Items()));
    }

    private static bool IsRegistryLike(LeftoverItem i) => i.Kind is LeftoverKind.RegistryKey or LeftoverKind.RegistryValue or LeftoverKind.Service or LeftoverKind.ScheduledTask;
    private static bool IsFileLike(LeftoverItem i) => i.Kind is LeftoverKind.Folder or LeftoverKind.File;

    // ------------------------------------------------------------------ kerangka

    private void ShowWizard(string title, string step, UIElement body, params Button[] buttons)
    {
        var header = Stack(Label(title, 12, false, "Muted"), Label(step, 20, true, "Accent"));
        header.Margin = new Thickness(0, 0, 0, 10);
        var footer = Row(buttons);
        footer.HorizontalAlignment = HorizontalAlignment.Right;
        footer.Margin = new Thickness(0, 10, 0, 0);
        if (Get<Grid>("Overlay").IsVisible)
            CloseOverlay();
        var focus = buttons.LastOrDefault(b => b.IsEnabled) ?? buttons.First();
        OpenOverlay(Framed(header, body, footer), focus, 940, 620);
    }

    private Button Disabled(string title)
    {
        var b = ActionButton(title, () => { });
        b.IsEnabled = false;
        return b;
    }

    private UIElement Busy(string text) => Stack(Label(text), new ProgressBar { IsIndeterminate = true, Height = 4 });

    // ------------------------------------------------------------------ langkah 0 dan 1: uninstall

    private void StartUninstallWizard(InstalledApp app)
    {
        if (!AdminMode && !app.IsStoreApp && app.RegistryView.StartsWith("HKLM", StringComparison.Ordinal))
        {
            ShowWizard("Uninstall " + app.Name, "Butuh hak Administrator", Stack(
                    Label("Agar sisa di Program Files, ProgramData dan HKLM bisa dihapus, jalankan Uninstaller sebagai Administrator. ZidWindowsApps dibuka ulang dan langsung kembali ke langkah ini."),
                    Label("Tanpa Admin, uninstaller bawaan tetap bisa berjalan (Windows meminta izin sendiri), tetapi sebagian sisa tidak bisa dihapus.", 12, false, "Muted")),
                ActionButton("Batal", CloseOverlay),
                ActionButton("Lanjut tanpa Admin", () => ShowUninstallStep(app)),
                ActionButton("Buka ulang sebagai Admin", () =>
                {
                    LeftoverService.SavePending(new PendingUninstall { Phase = PendingUninstall.PhaseUninstall, App = app });
                    CloseOverlay();
                    RelaunchElevated("--tab=uninstaller --resume-uninstall", LeftoverService.DeletePending);
                }, "primary"));
            return;
        }
        ShowUninstallStep(app);
    }

    private void ShowUninstallStep(InstalledApp app)
    {
        var stages = app.IsStoreApp
            ? new[] { (UninstallStage.Uninstaller, "Menghapus paket Microsoft Store"), (UninstallStage.Verify, "Memastikan paket sudah terhapus") }
            : new[]
            {
                (UninstallStage.Fingerprint, "Membuat jejak aplikasi (folder dan exe) untuk pencarian sisa"),
                (UninstallStage.StopProcesses, "Menghentikan service dan proses aplikasi (force kill)"),
                (UninstallStage.Uninstaller, "Menjalankan uninstaller bawaan aplikasi"),
                (UninstallStage.Verify, "Memastikan aplikasi hilang dari daftar Windows"),
            };
        var marks = new Dictionary<UninstallStage, TextBlock>();
        var list = new StackPanel();
        foreach (var (stage, text) in stages)
        {
            var mark = Label("", 12, true, "Muted");
            mark.Width = 90;
            marks[stage] = mark;
            var row = new DockPanel { Margin = new Thickness(0, 6, 0, 0) };
            DockPanel.SetDock(mark, Dock.Left);
            row.Children.Add(mark);
            row.Children.Add(Label(text));
            list.Children.Add(row);
        }
        void Mark(UninstallStage stage, string text, string color)
        {
            if (!marks.TryGetValue(stage, out var t)) return;
            t.Text = text;
            t.SetResourceReference(TextBlock.ForegroundProperty, color);
        }
        void Reset()
        {
            foreach (var s in marks.Keys) Mark(s, "Menunggu", "Muted");
        }
        Reset();

        var note = Label(app.IsStoreApp
            ? "Paket Store dihapus untuk " + (AdminMode ? "semua pengguna." : "pengguna saat ini.")
            : "Semua proses dari folder instalasi akan dihentikan paksa. Data yang belum disimpan akan hilang.", 12, false, "Muted");
        var close = ActionButton("Batal", CloseOverlay);
        Button start = null!;
        start = ActionButton("Mulai uninstall", async () =>
        {
            Reset();
            start.IsEnabled = close.IsEnabled = false;
            working = true;
            UninstallStage? running = null;
            var progress = new Progress<UninstallStage>(s =>
            {
                if (running is { } previous) Mark(previous, "Selesai", "Ink");
                running = s;
                Mark(s, "Berjalan…", "Accent");
            });
            UninstallOutcome outcome;
            try
            {
                outcome = await Task.Run(() => InstalledAppsService.UninstallFully(app, progress));
            }
            catch (Exception ex)
            {
                outcome = new UninstallOutcome(false, false, ex.Message);
            }
            finally
            {
                working = false;
            }
            ready.Remove("uninstaller");
            App.Logger.Write("Uninstall " + app.Name + ": " + outcome.Message);

            if (outcome.Removed)
            {
                foreach (var s in marks.Keys) Mark(s, "Selesai", "Ink");
                removedApp = app;
                showRemoved = true;
                inspected = null;
                leftovers.Clear();
                Render();
                ShowModeStep(app, outcome.Message);
                return;
            }

            if (running is { } failed) Mark(failed, "Gagal", "Danger");
            note.Text = outcome.Message + " Pemindaian sisa dilewati karena aplikasi masih terdaftar.";
            note.SetResourceReference(TextBlock.ForegroundProperty, "Danger");
            close.Content = "Tutup";
            start.Content = "Coba lagi";
            start.IsEnabled = close.IsEnabled = true;
        }, "danger");
        ShowWizard("Uninstall " + app.Name, "Analisis awal dan uninstall", Scroll(Stack(list, note)), close, start);
    }

    // ------------------------------------------------------------------ pilihan mode dan pemindaian

    private void ShowModeStep(InstalledApp app, string message = "")
    {
        var options = new (LeftoverScanMode Mode, string Title, string Detail)[]
        {
            (LeftoverScanMode.Aman, "Aman", "Hanya sisa yang jelas terhubung: folder instalasi, shortcut, service, task, dan registry yang menyebut folder aplikasi. Paling cepat."),
            (LeftoverScanMode.Sedang, "Sedang (disarankan)", "Ditambah lokasi umum: folder dan key bernama aplikasi, serta jejak exe di registry (MuiCache, Compatibility Assistant)."),
            (LeftoverScanMode.Lanjutan, "Lanjutan", "Pemindaian menyeluruh: ditambah kecocokan nama lemah, asosiasi file (ProgID) dan folder Windows Installer. Periksa hasilnya dengan teliti."),
        };
        var panel = new StackPanel();
        foreach (var o in options)
        {
            var radio = new RadioButton { GroupName = "LeftoverScanMode", IsChecked = o.Mode == wizardMode, Content = Stack(Label(o.Title, 14, true), Label(o.Detail, 12, false, "Muted")) };
            AutomationProperties.SetName(radio, o.Title);
            radio.Checked += (_, _) => wizardMode = o.Mode;
            panel.Children.Add(radio);
        }
        var body = Stack(Label(message.Length > 0 ? message : "Pindai sisa file, folder dan item registry milik aplikasi ini."),
            Label("Mode pemindaian", 15, true), panel);
        ShowWizard("Uninstall " + app.Name, "Pindai sisa aplikasi", Scroll(body), ActionButton("Tutup", CloseOverlay), ActionButton("Pindai", () => _ = RunWizardScan(app, null), "primary"));
    }

    private async Task RunWizardScan(InstalledApp app, ICollection<string>? selected)
    {
        ShowWizard("Uninstall " + app.Name, "Memindai sisa aplikasi", Busy("Mode " + wizardMode + ": memindai registry, file, folder, shortcut, task dan service…"), Disabled("Batal"));
        working = true;
        try
        {
            await ScanLeftovers(app, wizardMode);
        }
        catch (Exception ex)
        {
            working = false;
            ShowWizard("Uninstall " + app.Name, "Pemindaian gagal", Label(ex.Message), ActionButton("Tutup", CloseOverlay));
            return;
        }
        finally
        {
            working = false;
        }

        if (selected is { Count: > 0 })
            foreach (var i in leftovers) i.Selected = selected.Contains(i.Id);
        App.Logger.Write("Mencari leftover " + app.Name + " (mode " + wizardMode + "): " + leftovers.Count + " kandidat.");
        Render();
        if (leftovers.Any(IsRegistryLike)) ShowRegistryStep(app);
        else ShowFilesStep(app);
    }

    // ------------------------------------------------------------------ pohon bercentang

    private static TreeNode BuildTree(string rootName, IEnumerable<(string[] Segments, LeftoverItem Item)> entries)
    {
        var root = new TreeNode { Name = rootName, Path = rootName };
        foreach (var (segments, item) in entries)
        {
            var node = root;
            foreach (var segment in segments)
            {
                var next = node.Children.FirstOrDefault(c => c.Name.Equals(segment, StringComparison.OrdinalIgnoreCase));
                if (next == null)
                {
                    next = new TreeNode { Name = segment, Path = node == root ? segment : node.Path + "\\" + segment };
                    node.Children.Add(next);
                }
                node = next;
            }
            node.Item = item;
        }
        return root;
    }

    /// <summary>Mencentang sebuah node mencentang semua item di bawahnya; node induk menampilkan penuh/kosong/sebagian.</summary>
    private (TreeView Tree, Action Refresh) CheckTree(TreeNode root, Action changed, Action<TreeNode> selected)
    {
        var tree = new TreeView();
        AutomationProperties.SetName(tree, "Pohon leftover");

        (int Selected, int Total) State(TreeNode n)
        {
            int s = n.Item?.Selected == true ? 1 : 0, t = n.Item != null ? 1 : 0;
            foreach (var c in n.Children)
            {
                var (cs, ct) = State(c);
                s += cs;
                t += ct;
            }
            if (n.Box != null) n.Box.IsChecked = t == 0 || s == 0 ? false : s == t ? true : null;
            return (s, t);
        }
        void Refresh() => State(root);

        TreeViewItem Build(TreeNode n)
        {
            var box = new CheckBox { Margin = new Thickness(0, 0, 6, 0) };
            AutomationProperties.SetName(box, n.Name);
            n.Box = box;
            box.Click += (_, _) =>
            {
                var value = box.IsChecked == true;
                foreach (var i in n.Items()) i.Selected = value;
                Refresh();
                changed();
            };
            var header = new StackPanel { Orientation = Orientation.Horizontal };
            header.Children.Add(box);
            header.Children.Add(Label(n.Name, 12.5, n.Item != null));
            if (n.Item != null) header.Children.Add(Label("   " + n.Item.Confidence, 11, false, "Muted"));
            var view = new TreeViewItem { Header = header, IsExpanded = true, Tag = n };
            foreach (var c in n.Children.OrderBy(c => c.Item != null).ThenBy(c => c.Name, StringComparer.OrdinalIgnoreCase))
                view.Items.Add(Build(c));
            return view;
        }

        tree.Items.Add(Build(root));
        tree.SelectedItemChanged += (_, e) =>
        {
            if (e.NewValue is TreeViewItem { Tag: TreeNode n }) selected(n);
        };
        Refresh();
        return (tree, Refresh);
    }

    private TextBox PathBox()
    {
        var path = new TextBox { IsReadOnly = true, Margin = new Thickness(6, 0, 0, 0) };
        AutomationProperties.SetName(path, "Path");
        return path;
    }

    private UIElement PathRow(TextBox path)
    {
        var row = new DockPanel();
        var caption = Label("Path:");
        DockPanel.SetDock(caption, Dock.Left);
        row.Children.Add(caption);
        row.Children.Add(path);
        return row;
    }

    private static string Describe(LeftoverItem? item) => item == null ? "" : item.KindText + " · keyakinan " + item.Confidence + " · " + item.Reason;

    // ------------------------------------------------------------------ langkah 2: registry

    private static string[] RegistrySegments(LeftoverItem i)
    {
        var hive = i.IsHklm ? "HKEY_LOCAL_MACHINE" : "HKEY_CURRENT_USER";
        return i.Kind switch
        {
            LeftoverKind.Service => ("HKEY_LOCAL_MACHINE\\" + WindowsServices.ServicesKey + "\\" + i.Target).Split('\\'),
            LeftoverKind.ScheduledTask => new[] { "Task Scheduler" }.Concat(i.Target.Split('\\', StringSplitOptions.RemoveEmptyEntries)).ToArray(),
            LeftoverKind.RegistryValue => (hive + "\\" + i.Target).Split('\\').Append(i.ValueName.Length == 0 ? "(Default)" : i.ValueName).ToArray(),
            _ => (hive + "\\" + i.Target).Split('\\'),
        };
    }

    private void ShowRegistryStep(InstalledApp app, string status = "")
    {
        var items = leftovers.Where(IsRegistryLike).ToList();
        if (items.Count == 0)
        {
            ShowFilesStep(app, status);
            return;
        }

        var path = PathBox();
        var reason = Label("", 12, false, "Muted");
        var counts = Label("", 12, false, "Muted");
        Button remove = null!;
        void Count()
        {
            string Part(LeftoverKind kind, string name)
            {
                var all = items.Where(i => i.Kind == kind).ToList();
                return all.Count == 0 ? "" : name + " " + all.Count(i => i.Selected) + "/" + all.Count;
            }
            counts.Text = "Terpilih · " + string.Join(" · ", new[] { Part(LeftoverKind.RegistryKey, "Key"), Part(LeftoverKind.RegistryValue, "Value"), Part(LeftoverKind.Service, "Service"), Part(LeftoverKind.ScheduledTask, "Task") }.Where(p => p.Length > 0));
            remove.IsEnabled = items.Any(i => i.Selected);
        }
        var (tree, refresh) = CheckTree(BuildTree("Komputer", items.Select(i => (RegistrySegments(i), i))), Count, n =>
        {
            path.Text = n.Path;
            reason.Text = Describe(n.Item);
        });
        void SelectAll(bool value)
        {
            foreach (var i in items) i.Selected = value;
            refresh();
            Count();
        }
        remove = ActionButton("Hapus", () => ConfirmWizardDelete(app, items.Where(i => i.Selected).ToList(), s => ShowRegistryStep(app, s)), "danger");

        var info = Label("Item tebal adalah sisa yang akan dihapus; item lain hanya menunjukkan letaknya. Mencentang induk ikut mencentang semua isinya.", 12, false, "Muted");
        info.Margin = new Thickness(0, 0, 0, 6);
        var statusLabel = Label(status, 12, true);
        var bottom = Stack(PathRow(path), reason, counts, statusLabel);
        bottom.Margin = new Thickness(0, 8, 0, 0);
        Count();
        ShowWizard("Uninstall " + app.Name, "Sisa registry ditemukan", Framed(info, tree, bottom),
            ActionButton("Pilih semua", () => SelectAll(true)), ActionButton("Batalkan semua", () => SelectAll(false)), remove,
            ActionButton("Batal", CloseOverlay), ActionButton("Berikutnya", () => ShowFilesStep(app), "primary"));
    }

    // ------------------------------------------------------------------ langkah 3: file dan folder

    private void ShowFilesStep(InstalledApp app, string status = "")
    {
        var items = leftovers.Where(IsFileLike).ToList();
        if (items.Count == 0)
        {
            ShowWizardDone(app, status);
            return;
        }

        var path = PathBox();
        var reason = Label("", 12, false, "Muted");
        var counts = Label("", 12, false, "Muted");
        Button remove = null!;
        void Count()
        {
            var folders = items.Where(i => i.Kind == LeftoverKind.Folder).ToList();
            var files = items.Where(i => i.Kind == LeftoverKind.File).ToList();
            counts.Text = "Folder " + folders.Count(i => i.Selected) + "/" + folders.Count + " · File " + files.Count(i => i.Selected) + "/" + files.Count +
                          " · Total terpilih " + Format.Bytes(items.Where(i => i.Selected).Sum(i => i.SizeBytes ?? 0));
            remove.IsEnabled = items.Any(i => i.Selected);
        }

        UIElement view;
        Action refresh;
        if (filesAsTree)
        {
            var (tree, r) = CheckTree(BuildTree("Komputer", items.Select(i => (i.Target.Split('\\', StringSplitOptions.RemoveEmptyEntries), i))), Count, n =>
            {
                path.Text = n.Path;
                reason.Text = Describe(n.Item);
            });
            view = tree;
            refresh = r;
        }
        else
        {
            var table = Table("Sisa file dan folder", ("Path", "Target", 380), ("Ukuran", "SizeText", 90), ("Tanggal", "ModifiedText", 125), ("Keyakinan", "Confidence", 90), ("Alasan", "Reason", -1));
            table.Columns[1].SortMemberPath = "SizeBytes";
            table.Columns[2].SortMemberPath = "Modified";
            var box = new FrameworkElementFactory(typeof(CheckBox));
            box.SetBinding(CheckBox.IsCheckedProperty, new Binding("Selected") { Mode = BindingMode.TwoWay, UpdateSourceTrigger = UpdateSourceTrigger.PropertyChanged });
            box.SetBinding(AutomationProperties.NameProperty, new Binding("Target"));
            box.AddHandler(CheckBox.ClickEvent, new RoutedEventHandler((_, _) => Count()));
            table.Columns.Insert(0, new DataGridTemplateColumn { Header = "", Width = 44, CellTemplate = new DataTemplate { VisualTree = box } });
            table.ItemsSource = items;
            table.SelectionChanged += (_, _) =>
            {
                if (table.SelectedItem is LeftoverItem i)
                {
                    path.Text = i.Target;
                    reason.Text = Describe(i);
                }
            };
            view = table;
            refresh = () => { };
        }
        void SelectAll(bool value)
        {
            foreach (var i in items) i.Selected = value;
            refresh();
            Count();
        }
        remove = ActionButton("Hapus", () => ConfirmWizardDelete(app, items.Where(i => i.Selected).ToList(), s => ShowFilesStep(app, s)), "danger");

        var info = Label("Folder dihapus beserta seluruh isinya ke Recycle Bin; folder induk yang menjadi kosong ikut dihapus.", 12, false, "Muted");
        info.Margin = new Thickness(0, 0, 0, 6);
        var bottom = Stack(PathRow(path), reason, counts, Label(status, 12, true));
        bottom.Margin = new Thickness(0, 8, 0, 0);
        Count();
        ShowWizard("Uninstall " + app.Name, "Sisa file dan folder ditemukan", Framed(info, view, bottom),
            ActionButton("Pilih semua", () => SelectAll(true)), ActionButton("Batalkan semua", () => SelectAll(false)),
            ActionButton(filesAsTree ? "Tampilan daftar" : "Tampilan pohon", () =>
            {
                filesAsTree = !filesAsTree;
                ShowFilesStep(app, status);
            }),
            remove, ActionButton("Selesai", () =>
            {
                CloseOverlay();
                Render();
            }, "primary"));
    }

    private void ShowWizardDone(InstalledApp app, string status)
    {
        var remaining = leftovers.Count;
        var body = Stack(Label(status.Length > 0 ? status : "Tidak ditemukan sisa file atau folder dengan mode " + wizardMode + "."),
            Label(remaining == 0 ? "Tidak ada sisa yang tersisa di daftar." : remaining + " item sisa tidak dipilih dan dibiarkan.", 12, false, "Muted"));
        ShowWizard("Uninstall " + app.Name, "Selesai", body, ActionButton("Selesai", () =>
        {
            CloseOverlay();
            Render();
        }, "primary"));
    }

    // ------------------------------------------------------------------ penghapusan

    private void ConfirmWizardDelete(InstalledApp app, List<LeftoverItem> chosen, Action<string> back)
    {
        if (chosen.Count == 0) return;
        var kinds = string.Join(", ", chosen.GroupBy(i => i.KindText).Select(g => g.Count() + " " + g.Key.ToLowerInvariant()));
        var needAdmin = AdminMode ? new List<LeftoverItem>() : chosen.Where(LeftoverService.NeedsAdmin).ToList();
        var body = Stack(Label("Hapus " + chosen.Count + " item milik " + app.Name + "?", 16, true), Label(kinds),
            Label("Folder dihapus beserta seluruh isinya ke Recycle Bin. Key registry, task dan service dicadangkan ke " + AppPaths.RegistryBackupDirectory +
                  ". Folder dan key induk yang menjadi kosong ikut dihapus.", 12, false, "Muted"));
        var buttons = new List<Button> { ActionButton("Kembali", () => back("")) };
        if (needAdmin.Count > 0)
        {
            body.Children.Add(Label(needAdmin.Count + " item (Program Files, ProgramData, HKLM, atau service) hanya bisa dihapus sebagai Administrator. " +
                                    "Buka ulang sebagai Admin: ZidWindowsApps memindai ulang dengan mode yang sama lalu menampilkan pilihan Anda lagi.", 13, true));
            var partial = chosen.Except(needAdmin).ToList();
            var withoutAdmin = ActionButton("Hapus yang bisa saja (" + partial.Count + ")", () => _ = RunWizardDelete(app, partial, back));
            withoutAdmin.IsEnabled = partial.Count > 0;
            buttons.Add(withoutAdmin);
            buttons.Add(ActionButton("Buka ulang sebagai Admin", () =>
            {
                var (folders, executables) = LeftoverService.GetFingerprint(app);
                LeftoverService.SavePending(new PendingUninstall
                {
                    Phase = PendingUninstall.PhaseLeftovers,
                    App = app,
                    Folders = folders,
                    Executables = executables,
                    Mode = wizardMode,
                    Selected = leftovers.Where(i => i.Selected).Select(i => i.Id).ToList(),
                });
                CloseOverlay();
                RelaunchElevated("--tab=uninstaller --resume-uninstall", LeftoverService.DeletePending);
            }, "primary"));
        }
        else
            buttons.Add(ActionButton("Hapus", () => _ = RunWizardDelete(app, chosen, back), "danger"));
        ShowWizard("Uninstall " + app.Name, "Konfirmasi penghapusan", Scroll(body), buttons.ToArray());
    }

    private async Task RunWizardDelete(InstalledApp app, List<LeftoverItem> chosen, Action<string> back)
    {
        ShowWizard("Uninstall " + app.Name, "Menghapus sisa aplikasi", Busy("Menghapus " + chosen.Count + " item beserta folder dan key induk yang menjadi kosong…"), Disabled("Batal"));
        working = true;
        var installed = apps.ToList();
        var excluded = App.Settings.ExcludedPaths.ToList();
        LeftoverRemoval result;
        try
        {
            result = await Task.Run(() => LeftoverService.RemoveAll(chosen, installed, excluded));
        }
        catch (Exception ex)
        {
            result = new LeftoverRemoval(new List<LeftoverItem>(), new List<string> { ex.Message }, new List<string>());
        }
        finally
        {
            working = false;
        }
        leftovers.RemoveAll(result.Removed.Contains);
        var summary = result.Removed.Count + " dihapus" +
                      (result.EmptyParents.Count > 0 ? ", " + result.EmptyParents.Count + " folder/key induk kosong ikut dihapus" : "") +
                      (result.Failures.Count > 0 ? ", " + result.Failures.Count + " gagal: " + result.Failures[0] : "") + ".";
        App.Logger.Write("Hapus leftover " + app.Name + ": " + summary);
        Render();
        back(summary);
    }

    // ------------------------------------------------------------------ lanjut sebagai Administrator

    private async Task ResumeUninstall()
    {
        var pending = LeftoverService.TakePending(out var notice);
        if (pending == null)
        {
            Notify("Uninstall tertunda tidak ditemukan atau sudah lewat 15 menit.");
            return;
        }
        if (!AdminMode)
        {
            Notify("ZidWindowsApps belum berjalan sebagai Administrator.");
            return;
        }

        working = true;
        try
        {
            apps = await Task.Run(InstalledAppsService.GetInstalledApps);
            ready.Add("uninstaller");
        }
        catch (Exception ex)
        {
            Notify("Daftar aplikasi tidak dapat dibaca: " + ex.Message);
            return;
        }
        finally
        {
            working = false;
        }
        if (notice.Length > 0)
            Notify(notice);
        wizardMode = pending.Mode;

        if (pending.Phase == PendingUninstall.PhaseUninstall)
        {
            // Identitas dari file hanya dipakai untuk mencari aplikasi yang benar-benar terdaftar di Windows.
            var app = apps.FirstOrDefault(a => a.Name == pending.App.Name && a.RegistryView == pending.App.RegistryView &&
                                               a.RegistrySubKey == pending.App.RegistrySubKey && a.PackageFullName == pending.App.PackageFullName);
            if (app == null)
            {
                Notify(pending.App.Name + " sudah tidak terpasang.");
                return;
            }
            inspected = app;
            showRemoved = false;
            if (current != "uninstaller") Navigate("uninstaller");
            else Render();
            ShowUninstallStep(app);
            return;
        }

        var removed = pending.App;
        LeftoverService.RestoreFingerprint(removed, pending.Folders, pending.Executables);
        removedApp = removed;
        showRemoved = true;
        inspected = null;
        if (current != "uninstaller") Navigate("uninstaller");
        else Render();
        await RunWizardScan(removed, pending.Selected);
    }
}
