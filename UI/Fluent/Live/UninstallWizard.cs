using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;

namespace ZidWindowsApps.Fluent;

// Wizard uninstall: uninstall (atau paksa uninstall bila uninstaller tidak ada), pilih kedalaman pindai,
// lalu satu layar tinjau berisi sisa per kategori dengan centang per kelompok.
internal sealed partial class LiveWindow
{
    private LeftoverScanMode wizardMode = LeftoverScanMode.Standar;
    private bool wizardForced;

    private static readonly (string Key, string Title, Func<LeftoverItem, bool> Match)[] ReviewGroups =
    {
        ("files", "Folder & file", i => i.Kind is LeftoverKind.Folder or LeftoverKind.File),
        ("registry", "Registry", i => i.Kind == LeftoverKind.RegistryKey || (i.Kind == LeftoverKind.RegistryValue && !IsAutoStartValue(i))),
        ("autostart", "Auto-start & task", i => i.Kind == LeftoverKind.ScheduledTask || (i.Kind == LeftoverKind.RegistryValue && IsAutoStartValue(i))),
        ("services", "Service", i => i.Kind == LeftoverKind.Service),
    };

    private static bool IsAutoStartValue(LeftoverItem i) => i.Target.EndsWith(@"\Run", StringComparison.OrdinalIgnoreCase);

    // ------------------------------------------------------------------ kerangka

    private Border Chip(string text, bool active)
    {
        var label = Label(text, 12, active, active ? "Accent" : "Muted");
        var chip = new Border { Child = label, CornerRadius = new CornerRadius(12), Padding = new Thickness(12, 4, 12, 4), Margin = new Thickness(0, 0, 6, 0) };
        chip.SetResourceReference(Border.BackgroundProperty, active ? "Selected" : "Subtle");
        return chip;
    }

    /// <summary>Kerangka wizard: nama aplikasi, penanda langkah (1 Uninstall, 2 Pindai, 3 Tinjau), judul, isi, tombol.</summary>
    private void ShowWizard(string title, int step, string heading, UIElement body, params Button[] buttons)
    {
        var steps = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 6, 0, 8) };
        var names = new[] { wizardForced ? "Paksa uninstall" : "Uninstall", "Pindai", "Tinjau & bersihkan" };
        for (int i = 0; i < names.Length; i++)
            steps.Children.Add(Chip((i + 1) + "  " + names[i], i + 1 == step));
        var header = Stack(Label(title, 12, false, "Muted"), steps, Label(heading, 20, true));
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

    /// <summary>Daftar tahap dengan status; mengembalikan fungsi untuk mengubah status tiap tahap.</summary>
    private (StackPanel List, Action<UninstallStage, string, string> Mark, Action Reset) StageList((UninstallStage Stage, string Text)[] stages)
    {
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
        return (list, Mark, Reset);
    }

    // ------------------------------------------------------------------ langkah 1: uninstall / paksa uninstall

    private void StartUninstallWizard(InstalledApp app)
    {
        wizardForced = false;
        if (!AdminMode && !app.IsStoreApp && !app.IsPortable && app.RegistryView.StartsWith("HKLM", StringComparison.Ordinal))
        {
            ShowWizard("Uninstall " + app.Name, 1, "Butuh hak Administrator", Stack(
                    Label("Agar sisa di Program Files, ProgramData dan HKLM bisa dihapus, jalankan Uninstaller sebagai Administrator. ZidWindowsApps dibuka ulang dan langsung kembali ke langkah ini."),
                    Label("Tanpa Admin, uninstaller bawaan tetap bisa berjalan (Windows meminta izin sendiri), tetapi sebagian sisa tidak bisa dihapus.", 12, false, "Muted")),
                ActionButton("Batal", CloseOverlay),
                ActionButton("Lanjut tanpa Admin", () => ContinueUninstall(app)),
                ActionButton("Buka ulang sebagai Admin", () =>
                {
                    var hash = LeftoverService.SavePending(new PendingUninstall { Phase = PendingUninstall.PhaseUninstall, App = app });
                    CloseOverlay();
                    RelaunchElevated("--tab=uninstaller --resume-uninstall " + PendingArgument + hash, LeftoverService.DeletePending);
                }, "primary"));
            return;
        }
        ContinueUninstall(app);
    }

    private void ContinueUninstall(InstalledApp app)
    {
        if (app.MissingUninstaller && !app.IsStoreApp) ShowForcedStep(app, "Uninstaller bawaan aplikasi ini tidak ditemukan.");
        else ShowUninstallStep(app);
    }

    private void ShowUninstallStep(InstalledApp app)
    {
        wizardForced = false;
        var stages = app.IsStoreApp
            ? new[] { (UninstallStage.Uninstaller, "Menghapus paket Microsoft Store"), (UninstallStage.Verify, "Memastikan paket sudah terhapus") }
            : new[]
            {
                (UninstallStage.Fingerprint, "Membuat jejak aplikasi (folder dan exe) untuk pencarian sisa"),
                (UninstallStage.StopProcesses, "Menghentikan service dan proses aplikasi (force kill)"),
                (UninstallStage.Uninstaller, "Menjalankan uninstaller bawaan aplikasi"),
                (UninstallStage.Verify, "Memastikan aplikasi hilang dari daftar Windows"),
            };
        var (list, mark, reset) = StageList(stages);
        var note = Label(app.IsStoreApp
            ? "Paket Store dihapus untuk " + (AdminMode ? "semua pengguna." : "pengguna saat ini.")
            : "Semua proses dari folder instalasi akan dihentikan paksa. Data yang belum disimpan akan hilang.", 12, false, "Muted");
        var close = ActionButton("Batal", CloseOverlay);
        var force = ActionButton("Paksa uninstall", () => ShowForcedStep(app, "Uninstaller bawaan gagal atau dibatalkan."));
        force.Visibility = Visibility.Collapsed;
        Button start = null!;
        start = ActionButton("Mulai uninstall", async () =>
        {
            reset();
            start.IsEnabled = close.IsEnabled = false;
            force.Visibility = Visibility.Collapsed;
            working = true;
            UninstallStage? running = null;
            var progress = new Progress<UninstallStage>(s =>
            {
                if (running is { } previous) mark(previous, "Selesai", "Ink");
                running = s;
                mark(s, "Berjalan…", "Accent");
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
                foreach (var (s, _) in stages) mark(s, "Selesai", "Ink");
                removedApp = app;
                showRemoved = true;
                inspected = null;
                leftovers.Clear();
                Render();
                ShowModeStep(app, outcome.Message);
                return;
            }

            if (running is { } failed) mark(failed, "Gagal", "Danger");
            note.Text = outcome.Message + " Sisa tidak dipindai karena aplikasi masih terdaftar." + (app.IsStoreApp ? "" : " Gunakan Paksa uninstall bila uninstaller bawaan rusak atau hilang.");
            note.SetResourceReference(TextBlock.ForegroundProperty, "Danger");
            close.Content = "Tutup";
            start.Content = "Coba lagi";
            start.IsEnabled = close.IsEnabled = true;
            if (!app.IsStoreApp) force.Visibility = Visibility.Visible;
        }, "danger");
        ShowWizard("Uninstall " + app.Name, 1, "Jalankan uninstaller", Scroll(Stack(list, note)), close, force, start);
    }

    /// <summary>Paksa uninstall: tanpa uninstaller bawaan. Proses dihentikan, lalu folder, registry dan entri uninstall dipindai.</summary>
    private void ShowForcedStep(InstalledApp app, string reason)
    {
        wizardForced = true;
        var (list, mark, reset) = StageList(new[]
        {
            (UninstallStage.Fingerprint, "Membuat jejak aplikasi (folder dan exe)"),
            (UninstallStage.StopProcesses, "Menghentikan service dan proses aplikasi (force kill)"),
        });
        var body = Stack(Label(reason, 13, true),
            Label("Paksa uninstall tidak menjalankan uninstaller. ZidWindowsApps menghentikan aplikasi, lalu memindai folder instalasi, sisa registry dan entri uninstall-nya untuk Anda tinjau sebelum dihapus.", 12, false, "Muted"),
            Label(app.IsPortable ? "Folder: " + app.InstallLocation : "Folder instalasi: " + (app.InstallLocation.Length > 0 ? app.InstallLocation : "tidak tercatat"), 12, false, "Muted"),
            list);
        var close = ActionButton("Batal", CloseOverlay);
        Button start = null!;
        start = ActionButton("Mulai paksa uninstall", async () =>
        {
            reset();
            start.IsEnabled = close.IsEnabled = false;
            working = true;
            UninstallStage? running = null;
            var progress = new Progress<UninstallStage>(s =>
            {
                if (running is { } previous) mark(previous, "Selesai", "Ink");
                running = s;
                mark(s, "Berjalan…", "Accent");
            });
            try
            {
                await Task.Run(() => InstalledAppsService.PrepareForcedUninstall(app, progress));
            }
            catch (Exception ex)
            {
                working = false;
                Notify("Paksa uninstall gagal: " + ex.Message);
                start.IsEnabled = close.IsEnabled = true;
                return;
            }
            finally
            {
                working = false;
            }
            App.Logger.Write("Paksa uninstall " + app.Name + ": proses dihentikan, sisa akan dipindai.");
            removedApp = app;
            showRemoved = true;
            inspected = null;
            leftovers.Clear();
            Render();
            ShowModeStep(app, "Aplikasi sudah dihentikan. Pilih kedalaman pindai untuk menemukan file, folder dan registry yang harus dihapus.");
        }, "danger");
        ShowWizard("Paksa uninstall " + app.Name, 1, "Paksa uninstall", Scroll(body), close, start);
    }

    // ------------------------------------------------------------------ langkah 2: pindai

    private void ShowModeStep(InstalledApp app, string message = "")
    {
        var options = new (LeftoverScanMode Mode, string Title, string Detail)[]
        {
            (LeftoverScanMode.Cepat, "Cepat", "Hanya sisa yang terhubung langsung: folder instalasi, shortcut, service, task, dan registry yang menyebut folder aplikasi."),
            (LeftoverScanMode.Standar, "Standar", "Disarankan. Ditambah folder dan key bernama aplikasi serta jejak exe di registry."),
            (LeftoverScanMode.Mendalam, "Mendalam", "Ditambah kecocokan nama lemah, asosiasi file (ProgID) dan folder Windows Installer. Periksa hasilnya dengan teliti."),
        };
        var cards = new List<Button>();
        void Paint()
        {
            foreach (var b in cards)
                b.SetResourceReference(BackgroundProperty, Equals(b.Tag, wizardMode) ? "Selected" : "Surface");
        }
        foreach (var o in options)
        {
            var card = new Button
            {
                Tag = o.Mode,
                HorizontalContentAlignment = HorizontalAlignment.Left,
                VerticalContentAlignment = VerticalAlignment.Top,
                Padding = new Thickness(14, 12, 14, 12),
                Margin = new Thickness(0, 0, 8, 0),
                MinHeight = 120,
                Content = Stack(Label(o.Title, 15, true), Label(o.Detail, 12, false, "Muted")),
            };
            AutomationProperties.SetName(card, o.Title);
            card.Click += (_, _) =>
            {
                wizardMode = o.Mode;
                Paint();
            };
            cards.Add(card);
        }
        Paint();
        var body = Stack(Label(message.Length > 0 ? message : "Cari file, folder dan registry yang ditinggalkan aplikasi ini."),
            Label("Kedalaman pemindaian", 15, true), Columns(3, cards.ToArray()));
        ShowWizard((wizardForced ? "Paksa uninstall " : "Uninstall ") + app.Name, 2, "Pindai sisa aplikasi", Scroll(body),
            ActionButton("Tutup", CloseOverlay), ActionButton("Pindai", () => _ = RunWizardScan(app, null), "primary"));
    }

    private async Task RunWizardScan(InstalledApp app, ICollection<string>? selected)
    {
        var title = (wizardForced ? "Paksa uninstall " : "Uninstall ") + app.Name;
        ShowWizard(title, 2, "Memindai…", Busy("Pemindaian " + wizardMode.ToString().ToLowerInvariant() + ": registry, file, folder, shortcut, task dan service."), Disabled("Batal"));
        working = true;
        try
        {
            await ScanLeftovers(app, wizardMode, wizardForced);
        }
        catch (Exception ex)
        {
            working = false;
            ShowWizard(title, 2, "Pemindaian gagal", Label(ex.Message), ActionButton("Tutup", CloseOverlay));
            return;
        }
        finally
        {
            working = false;
        }

        if (selected is { Count: > 0 })
            foreach (var i in leftovers) i.Selected = selected.Contains(i.Id);
        App.Logger.Write("Mencari leftover " + app.Name + " (" + wizardMode + (wizardForced ? ", paksa" : "") + "): " + leftovers.Count + " kandidat.");
        Render();
        ShowReviewStep(app);
    }

    // ------------------------------------------------------------------ langkah 3: tinjau & bersihkan

    private void ShowReviewStep(InstalledApp app, string status = "", string category = "all")
    {
        var title = (wizardForced ? "Paksa uninstall " : "Uninstall ") + app.Name;
        if (leftovers.Count == 0)
        {
            ShowWizardDone(app, status);
            return;
        }

        var groups = ReviewGroups.Select(g => (g.Key, g.Title, Items: leftovers.Where(g.Match).ToList())).Where(g => g.Items.Count > 0).ToList();
        if (category != "all" && groups.All(g => g.Key != category)) category = "all";
        var shown = category == "all" ? groups : groups.Where(g => g.Key == category).ToList();

        var rowBoxes = new List<(CheckBox Box, LeftoverItem Item)>();
        var groupBoxes = new List<(CheckBox Box, List<LeftoverItem> Items)>();
        var summary = Label("", 13, true);
        Button clean = null!;
        void Refresh()
        {
            foreach (var (box, item) in rowBoxes) box.IsChecked = item.Selected;
            foreach (var (box, items) in groupBoxes)
            {
                var n = items.Count(i => i.Selected);
                box.IsChecked = n == 0 ? false : n == items.Count ? true : null;
            }
            var chosen = leftovers.Where(i => i.Selected).ToList();
            summary.Text = "Terpilih " + chosen.Count + " dari " + leftovers.Count + " · " + Format.Bytes(chosen.Sum(i => i.SizeBytes ?? 0));
            clean.IsEnabled = chosen.Count > 0;
        }

        // Kiri: kategori
        var nav = new StackPanel();
        void NavButton(string key, string text)
        {
            var b = ActionButton(text, () => ShowReviewStep(app, status, key));
            b.HorizontalAlignment = HorizontalAlignment.Stretch;
            b.HorizontalContentAlignment = HorizontalAlignment.Left;
            b.Margin = new Thickness(0, 0, 0, 6);
            b.SetResourceReference(BackgroundProperty, key == category ? "Selected" : "Surface");
            nav.Children.Add(b);
        }
        NavButton("all", "Semua (" + leftovers.Count + ")");
        foreach (var g in groups) NavButton(g.Key, g.Title + " (" + g.Items.Count + ")");

        // Kanan: kelompok dan item
        var list = new StackPanel();
        foreach (var g in shown)
        {
            var header = new CheckBox { Content = Label(g.Title + " · " + g.Items.Count + " item", 14, true), Margin = new Thickness(0, list.Children.Count == 0 ? 0 : 12, 0, 4) };
            AutomationProperties.SetName(header, g.Title);
            var items = g.Items;
            header.Click += (_, _) =>
            {
                var value = header.IsChecked == true;
                foreach (var i in items) i.Selected = value;
                Refresh();
            };
            groupBoxes.Add((header, items));
            list.Children.Add(header);
            foreach (var item in items.OrderByDescending(i => i.Score).ThenBy(i => i.Location, StringComparer.OrdinalIgnoreCase))
            {
                var meta = string.Join(" · ", new[] { item.KindText, "keyakinan " + item.Confidence, item.SizeText, item.ModifiedText }.Where(x => x.Length > 0));
                var box = new CheckBox { VerticalAlignment = VerticalAlignment.Top, Margin = new Thickness(18, 6, 6, 0) };
                AutomationProperties.SetName(box, item.Location);
                box.Click += (_, _) =>
                {
                    item.Selected = box.IsChecked == true;
                    Refresh();
                };
                rowBoxes.Add((box, item));
                var row = new DockPanel { Margin = new Thickness(0, 2, 0, 2) };
                DockPanel.SetDock(box, Dock.Left);
                row.Children.Add(box);
                row.Children.Add(Stack(Label(item.Location, 12.5), Label(meta, 11, false, "Muted"), Label(item.Reason, 11, false, "Muted")));
                list.Children.Add(row);
            }
        }

        void Select(Func<LeftoverItem, bool> rule)
        {
            foreach (var i in leftovers) i.Selected = rule(i);
            Refresh();
        }
        clean = ActionButton("Bersihkan terpilih", () => ConfirmWizardDelete(app, leftovers.Where(i => i.Selected).ToList(), s => ShowReviewStep(app, s, category)), "danger");
        var bottom = Stack(summary, Label(status, 12, true));
        bottom.Margin = new Thickness(0, 8, 0, 0);
        var body = Framed(Label("Centang kelompok untuk memilih seluruh isinya. Folder dihapus beserta isinya ke Recycle Bin; registry, task dan service dicadangkan dulu.", 12, false, "Muted"),
            Split(Card(Scroll(nav)), Card(Scroll(list)), 3, 9), bottom);
        Refresh();
        ShowWizard(title, 3, "Tinjau sisa aplikasi", body,
            ActionButton("Pilih yang Tinggi", () => Select(i => i.Confidence == LeftoverConfidence.Tinggi && !i.StillUsed)),
            ActionButton("Pilih semua", () => Select(_ => true)),
            ActionButton("Kosongkan", () => Select(_ => false)),
            clean,
            ActionButton("Selesai", () =>
            {
                CloseOverlay();
                Render();
            }, "primary"));
    }

    private void ShowWizardDone(InstalledApp app, string status)
    {
        var title = (wizardForced ? "Paksa uninstall " : "Uninstall ") + app.Name;
        var body = Stack(Label(status.Length > 0 ? status : "Tidak ditemukan sisa dengan pemindaian " + wizardMode.ToString().ToLowerInvariant() + "."),
            Label(leftovers.Count == 0 ? "Tidak ada sisa yang tertinggal di daftar." : leftovers.Count + " item sisa tidak dipilih dan dibiarkan.", 12, false, "Muted"));
        ShowWizard(title, 3, "Selesai", body, ActionButton("Tutup", () =>
        {
            CloseOverlay();
            Render();
        }, "primary"));
    }

    // ------------------------------------------------------------------ penghapusan

    private void ConfirmWizardDelete(InstalledApp app, List<LeftoverItem> chosen, Action<string> back)
    {
        if (chosen.Count == 0) return;
        var title = (wizardForced ? "Paksa uninstall " : "Uninstall ") + app.Name;
        var kinds = string.Join(", ", chosen.GroupBy(i => i.KindText).Select(g => g.Count() + " " + g.Key.ToLowerInvariant()));
        var needAdmin = AdminMode ? new List<LeftoverItem>() : chosen.Where(LeftoverService.NeedsAdmin).ToList();
        var body = Stack(Label("Hapus " + chosen.Count + " item milik " + app.Name + "?", 16, true), Label(kinds),
            Label("Folder dihapus beserta seluruh isinya ke Recycle Bin. Key registry, task dan service dicadangkan ke " + AppPaths.RegistryBackupDirectory +
                  " (bisa dipulihkan dari Pengaturan selama 30 hari). Folder dan key induk yang menjadi kosong ikut dihapus.", 12, false, "Muted"));
        var buttons = new List<Button> { ActionButton("Kembali", () => back("")) };
        if (needAdmin.Count > 0)
        {
            body.Children.Add(Label(needAdmin.Count + " item (Program Files, ProgramData, HKLM, atau service) hanya bisa dihapus sebagai Administrator. " +
                                    "Buka ulang sebagai Admin: ZidWindowsApps memindai ulang dengan pengaturan yang sama lalu menampilkan pilihan Anda lagi.", 13, true));
            var partial = chosen.Except(needAdmin).ToList();
            var withoutAdmin = ActionButton("Hapus yang bisa saja (" + partial.Count + ")", () => _ = RunWizardDelete(app, partial, back));
            withoutAdmin.IsEnabled = partial.Count > 0;
            buttons.Add(withoutAdmin);
            buttons.Add(ActionButton("Buka ulang sebagai Admin", () =>
            {
                var (folders, executables) = LeftoverService.GetFingerprint(app);
                var hash = LeftoverService.SavePending(new PendingUninstall
                {
                    Phase = PendingUninstall.PhaseLeftovers,
                    App = app,
                    Folders = folders,
                    Executables = executables,
                    Mode = wizardMode,
                    Forced = wizardForced,
                    Selected = leftovers.Where(i => i.Selected).Select(i => i.Id).ToList(),
                });
                CloseOverlay();
                RelaunchElevated("--tab=uninstaller --resume-uninstall " + PendingArgument + hash, LeftoverService.DeletePending);
            }, "primary"));
        }
        else
            buttons.Add(ActionButton("Hapus", () => _ = RunWizardDelete(app, chosen, back), "danger"));
        ShowWizard(title, 3, "Konfirmasi penghapusan", Scroll(body), buttons.ToArray());
    }

    private async Task RunWizardDelete(InstalledApp app, List<LeftoverItem> chosen, Action<string> back)
    {
        var title = (wizardForced ? "Paksa uninstall " : "Uninstall ") + app.Name;
        ShowWizard(title, 3, "Membersihkan…", Busy("Menghapus " + chosen.Count + " item beserta folder dan key induk yang menjadi kosong."), Disabled("Batal"));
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
        if (wizardForced) ready.Remove("uninstaller");
        var summary = result.Removed.Count + " dihapus" +
                      (result.EmptyParents.Count > 0 ? ", " + result.EmptyParents.Count + " folder/key induk kosong ikut dihapus" : "") +
                      (result.Failures.Count > 0 ? ", " + result.Failures.Count + " gagal: " + result.Failures[0] : "") + ".";
        App.Logger.Write("Hapus leftover " + app.Name + ": " + summary);
        Render();
        back(summary);
    }

    // ------------------------------------------------------------------ paksa uninstall dari folder

    private void PickPortableFolder()
    {
        var picker = new Microsoft.Win32.OpenFolderDialog { Title = "Pilih folder aplikasi yang ingin dipaksa uninstall" };
        if (picker.ShowDialog(this) != true) return;
        var app = InstalledAppsService.FromFolder(picker.FolderName, apps, out var error);
        if (app == null)
        {
            Notify(error);
            return;
        }
        if (!app.IsPortable && !app.MissingUninstaller)
        {
            Notify(app.Name + " terdaftar di Windows dan punya uninstaller. Gunakan Uninstall biasa.");
            inspected = app;
            showRemoved = false;
            Render();
            return;
        }
        ShowForcedStep(app, app.IsPortable ? "Aplikasi portabel dari folder pilihan (tidak terdaftar di Windows)." : "Uninstaller bawaan aplikasi ini tidak ditemukan.");
    }

    // ------------------------------------------------------------------ lanjut sebagai Administrator

    private const string PendingArgument = "--pending=";

    private async Task ResumeUninstall()
    {
        var hash = Environment.GetCommandLineArgs().FirstOrDefault(a => a.StartsWith(PendingArgument, StringComparison.Ordinal))?.Substring(PendingArgument.Length);
        var pending = LeftoverService.TakePending(hash, out var notice);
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
            ContinueUninstall(app);
            return;
        }

        var removed = pending.App;
        wizardForced = pending.Forced;
        LeftoverService.RestoreFingerprint(removed, pending.Folders, pending.Executables);
        removedApp = removed;
        showRemoved = true;
        inspected = null;
        if (current != "uninstaller") Navigate("uninstaller");
        else Render();
        await RunWizardScan(removed, pending.Selected);
    }
}
