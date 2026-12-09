using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Win32;

namespace ZidWindowsApps;

/// <summary>Jejak aplikasi yang diambil sebelum uninstaller dijalankan (folder dan nama exe-nya).</summary>
public sealed class UninstallFingerprint
{
    public List<string> Folders { get; } = new();
    public HashSet<string> Executables { get; } = new(StringComparer.OrdinalIgnoreCase);
}

/// <summary>
/// Pencarian sisa aplikasi setelah uninstall: jejak aplikasi diambil sebelum uninstall, lalu tiap kandidat diberi skor
/// keyakinan dari kecocokan nama, lokasi publisher, koneksi eksplisit dan penalti (diadaptasi dari Bulk Crap Uninstaller).
/// </summary>
public static partial class LeftoverService
{
    private static readonly ConditionalWeakTable<InstalledApp, UninstallFingerprint> Fingerprints = new();

    private static readonly HashSet<string> SkippedFolders = new(StringComparer.OrdinalIgnoreCase)
    {
        "Microsoft", "Windows", "Packages", "Temp", "Programs", "WindowsApps", "Package Cache", "Common Files", "Windows NT",
        "Internet Explorer", "Windows Defender", "Windows Mail", "Windows Media Player", "Windows Photo Viewer", "Windows Sidebar",
        "WindowsPowerShell", "Microsoft.NET", "dotnet", "Reference Assemblies", "MSBuild", "Desktop", "Documents", "Downloads",
        "Start Menu", "Startup", "Administrative Tools", "Accessibility", "Accessories", "System Tools", "Maintenance", "ZidWindowsApps",
        "System", "Microsoft Shared", "Services", "SpeechEngines", "Designer", "Windows Kits", "Windows Sidebar", "Windows Photo Viewer",
    };

    private static readonly HashSet<string> SkippedKeys = new(StringComparer.OrdinalIgnoreCase)
    {
        "Microsoft", "Wow6432Node", "Windows", "Classes", "Clients", "RegisteredApplications", "Policies", "ODBC", "ZidWindowsApps",
    };

    // Nama terlalu umum: kecocokan dengan nama ini diberi penalti.
    private static readonly HashSet<string> QuestionableNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "common", "shared", "data", "temp", "tmp", "cache", "caches", "update", "updates", "updater", "logs", "log", "plugins",
        "settings", "config", "bin", "lib", "x64", "x86", "users", "user", "tools", "programs", "packages", "installer", "app", "apps",
        "setup", "install", "uninstall", "launcher", "helper", "service", "runtime", "client", "desktop",
        "system", "core", "framework", "frameworks", "services", "driver", "drivers", "components", "resources", "support", "assets",
        "modules", "addins", "extensions", "sdk", "engine", "engines", "media", "help", "docs", "documentation", "locales", "lang",
    };

    // Kata umum yang tidak pernah cukup sebagai bukti kecocokan, walau menjadi bagian nama exe aplikasi
    // (mis. exe "SystemUpdateAddin" tidak boleh membuat folder "System" dianggap mirip).
    private static readonly HashSet<string> GenericWords = new(QuestionableNames, StringComparer.OrdinalIgnoreCase);

    private static readonly HashSet<string> GenericExecutables = new(StringComparer.OrdinalIgnoreCase)
    {
        "unins000", "unins001", "uninstall", "uninst", "uninstaller", "setup", "update", "updater", "helper", "crashreporter",
        "crashpad_handler", "launcher", "install", "installer", "remove", "maintenancetool", "elevate", "notification_helper",
    };

    // ------------------------------------------------------------------ jejak sebelum uninstall

    /// <summary>Dipanggil sebelum uninstaller dijalankan, saat folder dan exe aplikasi masih ada.</summary>
    public static void CaptureFingerprint(InstalledApp app)
    {
        var print = new UninstallFingerprint();
        foreach (var folder in InstalledAppsService.InstallFolders(app))
        {
            print.Folders.Add(folder);
            try
            {
                var options = new EnumerationOptions { RecurseSubdirectories = true, MaxRecursionDepth = 2, IgnoreInaccessible = true, AttributesToSkip = FileAttributes.ReparsePoint };
                foreach (var exe in Directory.EnumerateFiles(folder, "*.exe", options).Take(300))
                {
                    var stem = Path.GetFileNameWithoutExtension(exe);
                    if (stem.Length >= 3 && !GenericExecutables.Contains(stem)) print.Executables.Add(stem);
                }
            }
            catch { }
        }
        Fingerprints.AddOrUpdate(app, print);
    }

    // ------------------------------------------------------------------ pencocokan nama

    private sealed class Context
    {
        public InstalledApp App = null!;
        public List<string> Names = new();                     // kunci nama produk (sudah dinormalisasi)
        public string Publisher = "";
        public HashSet<string> Executables = new(StringComparer.OrdinalIgnoreCase);
        public List<string> KnownFolders = new();              // folder instalasi (boleh sudah terhapus)
        public List<string> OtherFolders = new();              // folder aplikasi lain yang masih terpasang
        public HashSet<string> OtherNames = new(StringComparer.OrdinalIgnoreCase);
        public HashSet<string> OtherFamilies = new(StringComparer.OrdinalIgnoreCase);
        public List<string> Excluded = new();
        public LeftoverScanMode Mode = LeftoverScanMode.Standar;
        public List<LeftoverItem> Items = new();
        public HashSet<string> Seen = new(StringComparer.OrdinalIgnoreCase);
    }

    private static readonly Regex ParenthesizedJunk = new(@"\((?=[^)]*(\d|x64|x86|bit|amd64|arm|\b[a-z]{2}-[a-z]{2}\b|remove only|user|machine))[^)]*\)", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex VersionToken = new(@"\b(v(ersion)?\s*)?\d+(\.\d+)+[a-z0-9\-]*\b", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex ArchToken = new(@"\b(x64|x86|amd64|arm64|win64|win32|64-bit|32-bit|64bit|32bit|[a-z]{2}-[a-z]{2})\b", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex CompanySuffix = new(@"[,.]?\s*\b(inc|llc|ltd|limited|corp|corporation|co|gmbh|ag|s\.?r\.?o|b\.?v|oy|ab|sa|pty|plc|software|technologies|technology)\b\.?", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    /// <summary>"Mozilla Firefox (x64 en-US)" -> "Mozilla Firefox", "7-Zip 23.01 (x64)" -> "7-Zip".</summary>
    internal static string NormalizeName(string name)
    {
        var s = ParenthesizedJunk.Replace(name, " ");
        s = VersionToken.Replace(s, " ");
        s = ArchToken.Replace(s, " ");
        s = Regex.Replace(s, @"\s+", " ");
        return s.Trim(' ', '-', '_', '–', ',', '.');
    }

    private static string Key(string s) => Regex.Replace(s.ToLowerInvariant(), @"[\s_\-\.]+", "");

    private static int Distance(string a, string b)
    {
        if (Math.Abs(a.Length - b.Length) > 2) return 3;
        var prev = new int[b.Length + 1];
        var cur = new int[b.Length + 1];
        for (int j = 0; j <= b.Length; j++) prev[j] = j;
        for (int i = 1; i <= a.Length; i++)
        {
            cur[0] = i;
            for (int j = 1; j <= b.Length; j++)
                cur[j] = Math.Min(Math.Min(cur[j - 1] + 1, prev[j] + 1), prev[j - 1] + (a[i - 1] == b[j - 1] ? 0 : 1));
            (prev, cur) = (cur, prev);
        }
        return prev[b.Length];
    }

    /// <summary>0 = cocok, 1 = mirip (salah satu mengandung yang lain), -1 = tidak cocok.</summary>
    private static int Match(Context c, string itemName)
    {
        var n = Key(NormalizeName(itemName.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? itemName[..^4] : itemName));
        if (n.Length < 3) return -1;
        int best = -1;
        foreach (var k in c.Names.Concat(c.Executables.Select(Key)))
        {
            if (k.Length < 3) continue;
            if (n == k || (Math.Min(n.Length, k.Length) >= 5 && Distance(n, k) <= 1)) return 0;
            if (Math.Min(n.Length, k.Length) >= 5 && (n.Contains(k) || k.Contains(n)) && !GenericWords.Contains(n.Length <= k.Length ? n : k)) best = 1;
        }
        return best;
    }

    private static bool IsPublisher(Context c, string name)
    {
        var n = Key(CompanySuffix.Replace(name, " "));
        return c.Publisher.Length >= 3 && n.Length >= 3 && (n == c.Publisher || (n.Length >= 4 && c.Publisher.StartsWith(n, StringComparison.Ordinal)));
    }

    private static bool UnderKnown(Context c, string? path) =>
        !string.IsNullOrWhiteSpace(path) && Path.IsPathRooted(path) && c.KnownFolders.Any(k => PathGuard.IsUnder(path, k));

    /// <summary>Skor ala BCU untuk folder/key bernama <paramref name="name"/> pada kedalaman <paramref name="level"/> (0/1).</summary>
    private static (int Score, string Reason)? Rate(Context c, string name, int level, string parentName)
    {
        var m = Match(c, name);
        if (m < 0) return null;
        var reasons = new List<string>();
        int score = (m == 0 ? 2 : -2) + (level == 0 ? 2 : 0);
        reasons.Add(m == 0 ? "nama cocok dengan aplikasi" : "nama mirip aplikasi");
        if (level > 0 && IsPublisher(c, parentName)) { score += 4; reasons.Add("berada di bawah folder publisher"); }
        if (IsPublisher(c, name) && !c.Names.Contains(Key(name))) { score -= 2; reasons.Add("nama sama dengan publisher"); }
        if (QuestionableNames.Contains(name)) { score -= 3; reasons.Add("nama terlalu umum"); }
        if (c.OtherNames.Contains(Key(name)) && !c.Names.Contains(Key(name))) { score -= 3; reasons.Add("juga cocok dengan aplikasi lain"); }
        return (score, string.Join(", ", reasons));
    }

    private static void Add(Context c, LeftoverItem item)
    {
        var id = item.Kind + "|" + (item.IsHklm ? "M" : "U") + "|" + item.Target + "|" + item.ValueName;
        if (item.Score < 0 || !c.Seen.Add(id)) return;
        if (item.Kind is LeftoverKind.Folder or LeftoverKind.File)
        {
            if (PathGuard.IsProtected(item.Target) || PathGuard.IsExcluded(item.Target, c.Excluded) || IsReparsePoint(item.Target)) return;
            if (c.OtherFolders.Any(o => PathGuard.IsUnder(item.Target, o))) return;   // isi folder aplikasi lain yang masih terpasang
            if (c.OtherFolders.Any(o => PathGuard.IsUnder(o, item.Target)))
            {
                item.StillUsed = true;
                item.Score -= 7;
                item.Reason += ", masih dipakai aplikasi lain";
                if (item.Score < 0) return;
            }
        }
        c.Items.Add(item);
    }

    internal static bool IsReparsePoint(string path)
    {
        try { return (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0; }
        catch { return false; }
    }

    // ------------------------------------------------------------------ pemindaian

    /// <summary>
    /// Cari sisa aplikasi yang sudah di-uninstall. Panggil dari background thread.
    /// Cepat: hanya yang terhubung jelas (skor ≥4). Standar: + skor ≥2 dan jejak exe di registry.
    /// Mendalam: + kecocokan lemah (skor ≥0), asosiasi file/ProgID dan folder Windows Installer.
    /// </summary>
    public static List<LeftoverItem> Find(InstalledApp app, IEnumerable<string> excludedPaths, IEnumerable<InstalledApp> installedApps, LeftoverScanMode mode = LeftoverScanMode.Standar, bool forced = false)
    {
        // Paksa uninstall: aplikasi masih terdaftar karena uninstaller-nya tidak ada; entri itu sendiri ikut menjadi sisa.
        if (!forced && InstalledAppsService.IsStillInstalled(app))
            throw new InvalidOperationException("Aplikasi masih terpasang. Leftover hanya dicari setelah uninstall benar-benar selesai.");

        var others = installedApps.Where(a => !ReferenceEquals(a, app) &&
            !(a.Name == app.Name && a.RegistrySubKey == app.RegistrySubKey && a.PackageFullName == app.PackageFullName)).ToList();
        var c = new Context { App = app, Excluded = excludedPaths.ToList(), Mode = mode };
        Fingerprints.TryGetValue(app, out var print);

        var display = NormalizeName(app.Name);
        c.Publisher = Key(CompanySuffix.Replace(NormalizeName(app.Publisher), " "));
        var names = new List<string> { display };
        var firstWord = display.Split(' ')[0];
        if (display.Contains(' ') && IsPublisher(c, firstWord)) names.Add(display[firstWord.Length..].Trim());   // "Mozilla Firefox" -> "Firefox"
        if (!app.IsStoreApp && app.RegistryKeyName.Length > 0 && !Guid.TryParse(app.RegistryKeyName.Trim('{', '}'), out _))
            names.Add(NormalizeName(app.RegistryKeyName));
        c.KnownFolders = (print?.Folders ?? new List<string>())
            .Concat(InstalledAppsService.InstallFolders(app, existingOnly: false))
            .Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        names.AddRange(c.KnownFolders.Select(f => Path.GetFileName(f) ?? ""));
        c.Names = names.Select(Key).Where((k, i) => k.Length >= (i == 0 ? 3 : 4)).Distinct().ToList();

        if (print != null) c.Executables.UnionWith(print.Executables);
        var iconExe = CommandLine.Executable(app.DisplayIcon.Split(',')[0]);
        if (iconExe.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) && !GenericExecutables.Contains(Path.GetFileNameWithoutExtension(iconExe)))
            c.Executables.Add(Path.GetFileNameWithoutExtension(iconExe));

        c.OtherFolders = others.Select(o => o.InstallLocation)
            .Where(l => !string.IsNullOrWhiteSpace(l) && Path.IsPathRooted(l)).Select(PathGuard.Normalize).ToList();
        c.OtherNames.UnionWith(others.Select(o => Key(NormalizeName(o.Name))).Where(k => k.Length >= 3));
        c.OtherFamilies.UnionWith(others.Select(o => o.PackageFamilyName).Where(f => f.Length > 0));

        if (app.IsStoreApp) ScanStorePackage(c);
        else
        {
            if (forced) ScanUninstallEntry(c);
            ScanKnownFolders(c);
            ScanFolders(c);
            ScanShortcuts(c);
            ScanRegistry(c);
            ScanRegistryEntries(c);
            ScanScheduledTasks(c);
            ScanServices(c);
            if (mode >= LeftoverScanMode.Standar) ScanExeTraces(c);
            if (mode == LeftoverScanMode.Mendalam)
            {
                ScanProgIds(c);
                ScanInstallerFolders(c);
            }
        }

        var minimum = mode switch { LeftoverScanMode.Cepat => 4, LeftoverScanMode.Standar => 2, _ => 0 };
        // Anak dari folder/key yang sudah terdaftar tidak perlu ditampilkan terpisah.
        var items = c.Items.Where(i => i.Score >= minimum).ToList();
        var result = items.Where(i => !items.Any(p => p != i && Contains(p, i))).ToList();
        foreach (var i in result)
        {
            i.Selected = i.Confidence == LeftoverConfidence.Tinggi && !i.StillUsed;
            if (i.Kind is LeftoverKind.Folder or LeftoverKind.File) FillSize(i);
        }
        return result.OrderByDescending(i => i.Score).ThenBy(i => i.Kind).ThenBy(i => i.Target, StringComparer.OrdinalIgnoreCase).Take(300).ToList();
    }

    /// <summary>Ukuran (folder: total isi, maks. 100.000 file, tanpa junction) dan tanggal terakhir diubah.</summary>
    private static void FillSize(LeftoverItem item)
    {
        try
        {
            if (File.Exists(item.Target))
            {
                var file = new FileInfo(item.Target);
                item.SizeBytes = file.Length;
                item.Modified = file.LastWriteTime;
                return;
            }
            if (!Directory.Exists(item.Target)) return;
            var dir = new DirectoryInfo(item.Target);
            item.Modified = dir.LastWriteTime;
            var options = new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true, AttributesToSkip = FileAttributes.ReparsePoint };
            item.SizeBytes = dir.EnumerateFiles("*", options).Take(100_000).Sum(f => f.Length);
        }
        catch { }
    }

    private static bool Contains(LeftoverItem parent, LeftoverItem child)
    {
        if (parent.Kind == LeftoverKind.Folder && child.Kind is LeftoverKind.Folder or LeftoverKind.File)
            return !parent.StillUsed && PathGuard.IsUnder(child.Target, parent.Target) &&
                   !PathGuard.Normalize(child.Target).Equals(PathGuard.Normalize(parent.Target), StringComparison.OrdinalIgnoreCase);
        if (parent.Kind == LeftoverKind.RegistryKey && child.Kind is LeftoverKind.RegistryKey or LeftoverKind.RegistryValue && parent.IsHklm == child.IsHklm)
            return child.Target.StartsWith(parent.Target + "\\", StringComparison.OrdinalIgnoreCase) ||
                   (child.Kind == LeftoverKind.RegistryValue && child.Target.Equals(parent.Target, StringComparison.OrdinalIgnoreCase));
        return false;
    }

    private const string UninstallKeyPath = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\";

    /// <summary>Entri uninstall milik aplikasi yang dipaksa uninstall (HKCU, HKLM 64-bit, atau HKLM 32-bit).</summary>
    private static void ScanUninstallEntry(Context c)
    {
        var app = c.App;
        if (app.IsPortable || app.IsStoreApp || !app.RegistrySubKey.StartsWith(UninstallKeyPath, StringComparison.OrdinalIgnoreCase)) return;
        var name = app.RegistrySubKey[UninstallKeyPath.Length..];
        if (name.Length == 0 || name.Contains('\\')) return;
        var target = app.RegistryView == "HKLM32" ? @"SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Uninstall\" + name : UninstallKeyPath + name;
        Add(c, new LeftoverItem { Kind = LeftoverKind.RegistryKey, IsHklm = app.RegistryView.StartsWith("HKLM", StringComparison.Ordinal), Target = target, Score = 10, Reason = "entri uninstall tanpa uninstaller yang berfungsi" });
    }

    private static void ScanKnownFolders(Context c)
    {
        foreach (var folder in c.KnownFolders.Where(Directory.Exists))
            Add(c, new LeftoverItem { Kind = LeftoverKind.Folder, Target = folder, Score = 10, Reason = "folder instalasi masih ada" });
    }

    private static IEnumerable<string> FolderRoots()
    {
        static string F(Environment.SpecialFolder f) => Environment.GetFolderPath(f);
        var profile = F(Environment.SpecialFolder.UserProfile);
        var local = F(Environment.SpecialFolder.LocalApplicationData);
        return new[]
        {
            F(Environment.SpecialFolder.ProgramFiles), F(Environment.SpecialFolder.ProgramFilesX86),
            F(Environment.SpecialFolder.CommonProgramFiles), F(Environment.SpecialFolder.CommonProgramFilesX86),
            F(Environment.SpecialFolder.CommonApplicationData), F(Environment.SpecialFolder.ApplicationData), local,
            local.Length > 0 ? Path.Combine(local, "Programs") : "", profile.Length > 0 ? Path.Combine(profile, "AppData", "LocalLow") : "",
            F(Environment.SpecialFolder.Programs), F(Environment.SpecialFolder.CommonPrograms), Path.GetTempPath(),
        }.Where(r => r.Length > 0 && Directory.Exists(r)).Select(PathGuard.Normalize).Distinct(StringComparer.OrdinalIgnoreCase);
    }

    private static List<string> Directories(string root, int max)
    {
        try
        {
            var options = new EnumerationOptions { IgnoreInaccessible = true, AttributesToSkip = FileAttributes.ReparsePoint };
            return Directory.EnumerateDirectories(root, "*", options).Take(max).ToList();
        }
        catch { return new List<string>(); }
    }

    private static void ScanFolders(Context c)
    {
        var temp = PathGuard.Normalize(Path.GetTempPath());
        foreach (var root in FolderRoots())
        {
            var isTemp = root.Equals(temp, StringComparison.OrdinalIgnoreCase);
            foreach (var dir in Directories(root, 4000))
            {
                var name = Path.GetFileName(dir);
                if (SkippedFolders.Contains(name)) continue;
                var rate = Rate(c, name, 0, "");
                if (isTemp)
                {
                    // Temp berisi banyak folder acak bernama mirip: hanya kecocokan penuh yang diusulkan.
                    if (rate is { Score: >= 2 }) Add(c, new LeftoverItem { Kind = LeftoverKind.Folder, Target = dir, Score = rate.Value.Score, Reason = rate.Value.Reason + ", di folder Temp" });
                    continue;
                }
                if (rate != null)
                {
                    Add(c, new LeftoverItem { Kind = LeftoverKind.Folder, Target = dir, Score = rate.Value.Score + (UnderKnown(c, dir) ? 4 : 0), Reason = rate.Value.Reason });
                    if (rate.Value.Score >= 2) continue;
                }

                // Level 1: <root>\<Publisher>\<Produk>
                var matched = 0;
                var children = Directories(dir, 300);
                foreach (var sub in children)
                {
                    var subRate = Rate(c, Path.GetFileName(sub), 1, name);
                    if (subRate == null) continue;
                    matched++;
                    Add(c, new LeftoverItem { Kind = LeftoverKind.Folder, Target = sub, Score = subRate.Value.Score + (UnderKnown(c, sub) ? 4 : 0), Reason = subRate.Value.Reason });
                }

                // Folder publisher yang isinya hanya sisa aplikasi ini ikut diusulkan (ala BCU "AllSubdirsMatched").
                if (matched > 0 && matched == children.Count && IsPublisher(c, name) && !HasFiles(dir))
                    Add(c, new LeftoverItem { Kind = LeftoverKind.Folder, Target = dir, Score = 6, Reason = "folder publisher yang hanya berisi sisa aplikasi ini" });
            }
        }
    }

    private static bool HasFiles(string dir)
    {
        try { return Directory.EnumerateFiles(dir).Any(); }
        catch { return true; }
    }

    private static void ScanStorePackage(Context c)
    {
        var family = c.App.PackageFamilyName;
        // Data paket yang keluarganya masih terpasang (mis. identitas palsu di file pending) tidak pernah diusulkan.
        if (family.Length == 0 || c.OtherFamilies.Contains(family)) return;
        var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        var data = Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData);
        foreach (var dir in new[] { Path.Combine(local, "Packages", family), Path.Combine(data, "Packages", family), Path.Combine(local, "Microsoft", "WindowsApps", family) })
            if (Directory.Exists(dir))
                Add(c, new LeftoverItem { Kind = LeftoverKind.Folder, Target = dir, Score = 10, Reason = "folder data paket Store yang sudah dihapus" });
    }

    // ------------------------------------------------------------------ shortcut

    [ComImport, Guid("00021401-0000-0000-C000-000000000046")]
    private class ShellLink { }

    [ComImport, InterfaceType(ComInterfaceType.InterfaceIsIUnknown), Guid("000214F9-0000-0000-C000-000000000046")]
    private interface IShellLinkW
    {
        void GetPath([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder file, int size, IntPtr findData, uint flags);
    }

    /// <summary>Target sebuah file .lnk ("" bila tidak terbaca, mis. shortcut MSI advertised).</summary>
    internal static string ShortcutTarget(string lnk)
    {
        object? link = null;
        try
        {
            link = new ShellLink();
            ((IPersistFile)link).Load(lnk, 0);
            var sb = new StringBuilder(1024);
            ((IShellLinkW)link).GetPath(sb, sb.Capacity, IntPtr.Zero, 0);
            return sb.ToString();
        }
        catch { return ""; }
        finally { if (link != null) Marshal.ReleaseComObject(link); }
    }

    private static void ScanShortcuts(Context c)
    {
        static string F(Environment.SpecialFolder f) => Environment.GetFolderPath(f);
        // Desktop hanya level teratas (subfolder Desktop berisi file pengguna); Start Menu sampai 3 level.
        var roots = new[]
        {
            (F(Environment.SpecialFolder.DesktopDirectory), 0), (F(Environment.SpecialFolder.CommonDesktopDirectory), 0),
            (F(Environment.SpecialFolder.StartMenu), 3), (F(Environment.SpecialFolder.CommonStartMenu), 3),
            (Path.Combine(F(Environment.SpecialFolder.ApplicationData), "Microsoft", "Internet Explorer", "Quick Launch", "User Pinned", "TaskBar"), 0),
        }.Where(r => r.Item1.Length > 0 && Directory.Exists(r.Item1));

        foreach (var (root, depth) in roots)
        {
            List<string> links;
            try
            {
                var options = new EnumerationOptions { RecurseSubdirectories = depth > 0, MaxRecursionDepth = depth, IgnoreInaccessible = true, AttributesToSkip = FileAttributes.ReparsePoint };
                links = Directory.EnumerateFiles(root, "*.lnk", options).Take(3000).ToList();
            }
            catch { continue; }

            foreach (var lnk in links)
            {
                var target = ShortcutTarget(lnk);
                var missing = target.Length > 0 && !File.Exists(target) && !Directory.Exists(target);
                if (UnderKnown(c, target))
                    Add(c, new LeftoverItem { Kind = LeftoverKind.File, Target = lnk, Score = 10, Reason = "shortcut menunjuk ke folder instalasi" });
                else if (missing && c.Executables.Contains(Path.GetFileNameWithoutExtension(target)))
                    Add(c, new LeftoverItem { Kind = LeftoverKind.File, Target = lnk, Score = 6, Reason = "shortcut rusak ke exe aplikasi" });
                else if ((missing || target.Length == 0) && Match(c, Path.GetFileNameWithoutExtension(lnk)) == 0)
                    Add(c, new LeftoverItem { Kind = LeftoverKind.File, Target = lnk, Score = missing ? 4 : 2, Reason = missing ? "shortcut rusak dengan nama aplikasi" : "shortcut dengan nama aplikasi" });
            }
        }
    }

    // ------------------------------------------------------------------ registry

    private static readonly (bool Hklm, string Path)[] SoftwareRoots =
    {
        (false, @"Software"), (false, @"Software\WOW6432Node"), (true, @"SOFTWARE"), (true, @"SOFTWARE\WOW6432Node"),
        (false, @"Software\Classes\VirtualStore\MACHINE\SOFTWARE"), (false, @"Software\Classes\VirtualStore\MACHINE\SOFTWARE\WOW6432Node"),
    };

    private static RegistryKey Hive(bool hklm) => RegistryKey.OpenBaseKey(hklm ? RegistryHive.LocalMachine : RegistryHive.CurrentUser, RegistryView.Registry64);

    /// <summary>True bila salah satu value string di key menyebut path di dalam folder instalasi.</summary>
    private static bool ReferencesKnown(Context c, RegistryKey key)
    {
        if (c.KnownFolders.Count == 0) return false;
        try
        {
            foreach (var name in key.GetValueNames().Take(60))
            {
                if (key.GetValue(name) is not string text || text.Length < 4) continue;
                var path = text.Contains(".exe", StringComparison.OrdinalIgnoreCase) ? CommandLine.Executable(text) : text.Trim().Trim('"');
                if (UnderKnown(c, path)) return true;
            }
        }
        catch { }
        return false;
    }

    // Key yang namanya tidak cocok tetapi menyebut folder instalasi bisa milik aplikasi lain (mis. importir browser),
    // kecuali namanya GUID: itu hampir selalu milik aplikasi yang sama.
    private static void AddKey(Context c, bool hklm, string path, (int Score, string Reason)? rate, bool explicitLink) =>
        Add(c, new LeftoverItem
        {
            Kind = LeftoverKind.RegistryKey,
            IsHklm = hklm,
            Target = path,
            Score = rate != null ? rate.Value.Score + (explicitLink ? 4 : 0) : Guid.TryParse(path[(path.LastIndexOf('\\') + 1)..].Trim('{', '}'), out _) ? 6 : 2,
            Reason = string.Join(", ", new[] { rate?.Reason, explicitLink ? "berisi path ke folder instalasi" : null }.Where(r => r != null)),
        });

    private static void ScanRegistry(Context c)
    {
        foreach (var (hklm, rootPath) in SoftwareRoots)
        {
            try
            {
                using var hive = Hive(hklm);
                using var root = hive.OpenSubKey(rootPath);
                if (root == null) continue;
                foreach (var name in root.GetSubKeyNames().Take(4000))
                {
                    if (SkippedKeys.Contains(name)) continue;
                    using var key = root.OpenSubKey(name);
                    if (key == null) continue;
                    var path = rootPath + "\\" + name;
                    var rate = Rate(c, name, 0, "");
                    var explicitLink = ReferencesKnown(c, key);
                    if (rate != null || explicitLink)
                    {
                        AddKey(c, hklm, path, rate, explicitLink);
                        if ((rate?.Score ?? 0) >= 2 || explicitLink) continue;
                    }

                    // Level 1: Software\<Publisher>\<Produk>
                    foreach (var subName in key.GetSubKeyNames().Take(500))
                    {
                        using var sub = key.OpenSubKey(subName);
                        if (sub == null) continue;
                        var subRate = Rate(c, subName, 1, name);
                        var subLink = ReferencesKnown(c, sub);
                        if (subRate != null || subLink) AddKey(c, hklm, path + "\\" + subName, subRate, subLink);
                    }
                }
            }
            catch { }
        }
    }

    private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string RunKeyWow = @"Software\WOW6432Node\Microsoft\Windows\CurrentVersion\Run";

    /// <summary>Skor perintah yang menjalankan exe: di folder instalasi (10), exe aplikasi yang hilang (6), atau nama cocok + exe hilang (4).</summary>
    private static (int Score, string Reason)? RateCommand(Context c, string name, string command)
    {
        var exe = CommandLine.Executable(command);
        if (exe.Length == 0 || PathGuard.IsUnder(exe, Environment.GetFolderPath(Environment.SpecialFolder.Windows))) return null;
        if (UnderKnown(c, exe)) return (10, "menjalankan exe dari folder instalasi");
        if (File.Exists(exe)) return null;
        if (c.Executables.Contains(Path.GetFileNameWithoutExtension(exe))) return (6, "menjalankan exe aplikasi yang sudah terhapus");
        if (Match(c, name) == 0) return (4, "nama cocok dan exe-nya sudah terhapus");
        return null;
    }

    private static void ScanRegistryEntries(Context c)
    {
        foreach (var hklm in new[] { false, true })
        {
            using var hive = Hive(hklm);

            // Value auto-start (Run) yang menunjuk ke aplikasi ini.
            foreach (var path in new[] { RunKey, RunKeyWow })
            {
                try
                {
                    using var run = hive.OpenSubKey(path);
                    if (run == null) continue;
                    foreach (var value in run.GetValueNames())
                        if (run.GetValue(value) is string cmd && RateCommand(c, value, cmd) is { } r)
                            Add(c, new LeftoverItem { Kind = LeftoverKind.RegistryValue, IsHklm = hklm, Target = path, ValueName = value, Score = r.Score, Reason = "auto-start " + r.Reason });
                }
                catch { }
            }

            // App Paths\<exe> dan Classes\Applications\<exe>.
            foreach (var parent in new[] { @"Software\Microsoft\Windows\CurrentVersion\App Paths", @"Software\Classes\Applications" })
            {
                try
                {
                    using var key = hive.OpenSubKey(parent);
                    if (key == null) continue;
                    foreach (var name in key.GetSubKeyNames())
                    {
                        if (!name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) continue;
                        var stem = Path.GetFileNameWithoutExtension(name);
                        if (!c.Executables.Contains(stem) && Match(c, stem) != 0) continue;
                        using var sub = key.OpenSubKey(name);
                        using var command = sub?.OpenSubKey(@"shell\open\command");
                        var exe = CommandLine.Executable((sub?.GetValue("") as string) ?? (command?.GetValue("") as string) ?? "");
                        if (exe.Length > 0 && File.Exists(exe) && !UnderKnown(c, exe)) continue;   // milik aplikasi lain yang masih ada
                        Add(c, new LeftoverItem { Kind = LeftoverKind.RegistryKey, IsHklm = hklm, Target = parent + "\\" + name, Score = UnderKnown(c, exe) ? 10 : 6, Reason = "registrasi exe aplikasi yang sudah terhapus" });
                    }
                }
                catch { }
            }

            // RegisteredApplications (Default Programs) yang Capabilities-nya sudah hilang.
            try
            {
                using var registered = hive.OpenSubKey(@"Software\RegisteredApplications");
                if (registered == null) continue;
                foreach (var value in registered.GetValueNames())
                {
                    if (Match(c, value) != 0 || registered.GetValue(value) is not string capabilities) continue;
                    using var cap = hive.OpenSubKey(capabilities);
                    Add(c, new LeftoverItem
                    {
                        Kind = LeftoverKind.RegistryValue,
                        IsHklm = hklm,
                        Target = @"Software\RegisteredApplications",
                        ValueName = value,
                        Score = cap == null ? 6 : 2,
                        Reason = cap == null ? "registrasi Default Programs tanpa aplikasi" : "registrasi Default Programs dengan nama aplikasi",
                    });
                }
            }
            catch { }
        }
    }

    // ------------------------------------------------------------------ scheduled task & service

    private static void ScanScheduledTasks(Context c)
    {
        const string script = @"Get-ScheduledTask | Where-Object { $_.TaskPath -notlike '\Microsoft\*' -and $_.TaskPath -notlike '\ZidWindowsApps\*' } |
ForEach-Object { [pscustomobject]@{ Path = $_.TaskPath + $_.TaskName; Name = $_.TaskName; Exec = (@($_.Actions | ForEach-Object { $_.Execute }) -join '|') } } |
ConvertTo-Json -Compress";
        try
        {
            var result = PowerShellService.Run(script, 60);
            if (!result.Success || string.IsNullOrWhiteSpace(result.Output)) return;
            using var doc = JsonDocument.Parse(result.Output);
            var tasks = doc.RootElement.ValueKind == JsonValueKind.Array ? doc.RootElement.EnumerateArray().ToList() : new List<JsonElement> { doc.RootElement };
            foreach (var t in tasks)
            {
                string Get(string p) => t.TryGetProperty(p, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : "";
                var path = Get("Path");
                if (path.Length == 0) continue;
                foreach (var exec in Get("Exec").Split('|', StringSplitOptions.RemoveEmptyEntries))
                {
                    // Action task menyimpan path exe tanpa argumen; beri kutip agar path bersepasi terbaca utuh.
                    var exe = exec.Trim();
                    if (RateCommand(c, Get("Name"), exe.StartsWith('"') ? exe : "\"" + exe + "\"") is not { } r) continue;
                    Add(c, new LeftoverItem { Kind = LeftoverKind.ScheduledTask, Target = path, Score = r.Score, Reason = "task " + r.Reason });
                    break;
                }
            }
        }
        catch { }
    }

    private static void ScanServices(Context c)
    {
        foreach (var service in WindowsServices.GetWin32Services())
            if (RateCommand(c, service.Name, service.ImagePath) is { } r)
                Add(c, new LeftoverItem { Kind = LeftoverKind.Service, Target = service.Name, Score = r.Score, Reason = $"service \"{service.DisplayName}\" {r.Reason}" });
    }

    // ------------------------------------------------------------------ jejak exe, asosiasi file, Windows Installer

    // Windows mencatat exe yang pernah dijalankan dengan nama value = path exe (jejak yang tertinggal setelah aplikasi dihapus).
    private static readonly (bool Hklm, string Path)[] ExeTraceKeys =
    {
        (false, @"Software\Classes\Local Settings\Software\Microsoft\Windows\Shell\MuiCache"),
        (false, @"Software\Microsoft\Windows NT\CurrentVersion\AppCompatFlags\Compatibility Assistant\Store"),
        (false, @"Software\Microsoft\Windows NT\CurrentVersion\AppCompatFlags\Layers"),
        (true, @"Software\Microsoft\Windows NT\CurrentVersion\AppCompatFlags\Layers"),
        (false, @"Software\Microsoft\Windows\CurrentVersion\Explorer\FeatureUsage\AppSwitched"),
        (false, @"Software\Microsoft\Windows\CurrentVersion\Explorer\FeatureUsage\ShowJumpView"),
        (false, @"Software\Microsoft\Windows\CurrentVersion\Explorer\FeatureUsage\AppBadgeUpdated"),
        (false, @"Software\Microsoft\Windows\CurrentVersion\Explorer\FeatureUsage\AppLaunch"),
    };

    private const string InstallerFoldersKey = @"Software\Microsoft\Windows\CurrentVersion\Installer\Folders";
    private static readonly Regex TraceSuffix = new(@"\.(FriendlyAppName|ApplicationCompany)$", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    /// <summary>Skor sebuah path exe: di folder instalasi (10) atau exe aplikasi yang sudah terhapus (6).</summary>
    private static (int Score, string Reason)? RateExePath(Context c, string exe)
    {
        if (!Path.IsPathRooted(exe) || PathGuard.IsUnder(exe, Environment.GetFolderPath(Environment.SpecialFolder.Windows))) return null;
        if (UnderKnown(c, exe)) return (10, "exe dari folder instalasi");
        if (!File.Exists(exe) && c.Executables.Contains(Path.GetFileNameWithoutExtension(exe))) return (6, "exe aplikasi yang sudah terhapus");
        return null;
    }

    private static void ScanExeTraces(Context c)
    {
        foreach (var (hklm, path) in ExeTraceKeys)
        {
            try
            {
                using var hive = Hive(hklm);
                using var key = hive.OpenSubKey(path);
                if (key == null) continue;
                foreach (var name in key.GetValueNames())
                    if (RateExePath(c, TraceSuffix.Replace(name, "")) is { } r)
                        Add(c, new LeftoverItem { Kind = LeftoverKind.RegistryValue, IsHklm = hklm, Target = path, ValueName = name, Score = r.Score, Reason = "jejak " + r.Reason });
            }
            catch { }
        }
    }

    private static readonly HashSet<string> ProtectedProgIds = new(StringComparer.OrdinalIgnoreCase)
    {
        "*", "CLSID", "Interface", "TypeLib", "AppID", "Applications", "Installer", "Directory", "Drive", "Folder", "AllFilesystemObjects",
        "exefile", "lnkfile", "htmlfile", "batfile", "cmdfile", "comfile", "regfile", "txtfile", "http", "https", "mailto", "ftp", "file",
        "InternetShortcut", "Network", "Printers", "Local Settings", "VirtualStore", "SystemFileAssociations", "MIME", "Unknown",
        "WOW6432Node", "PackagedCom", "ActivatableClasses", "Extensions", "DesktopBackground", "Component Categories",
    };

    /// <summary>ProgID milik aplikasi (bukan ekstensi .ext, bukan kunci sistem/Microsoft/Windows/AppX/GUID).</summary>
    internal static bool IsDeletableProgId(string name) =>
        name.Length > 1 && !name.StartsWith('.') && !name.StartsWith('{') && !ProtectedProgIds.Contains(name) &&
        !name.StartsWith("Microsoft.", StringComparison.OrdinalIgnoreCase) && !name.StartsWith("Windows.", StringComparison.OrdinalIgnoreCase) &&
        !name.StartsWith("ms-", StringComparison.OrdinalIgnoreCase) && !name.StartsWith("AppX", StringComparison.OrdinalIgnoreCase);

    private static void ScanProgIds(Context c)
    {
        if (c.KnownFolders.Count == 0 && c.Executables.Count == 0) return;
        foreach (var hklm in new[] { false, true })
        {
            try
            {
                using var hive = Hive(hklm);
                using var classes = hive.OpenSubKey(@"Software\Classes");
                if (classes == null) continue;
                foreach (var name in classes.GetSubKeyNames().Take(30000))
                {
                    if (!IsDeletableProgId(name)) continue;
                    using var command = classes.OpenSubKey(name + @"\shell\open\command");
                    if (command?.GetValue("") is not string text || RateExePath(c, CommandLine.Executable(text)) is not { } r) continue;
                    Add(c, new LeftoverItem { Kind = LeftoverKind.RegistryKey, IsHklm = hklm, Target = @"Software\Classes\" + name, Score = r.Score, Reason = "asosiasi file/ProgID yang menjalankan " + r.Reason });
                }
            }
            catch { }
        }
    }

    private static void ScanInstallerFolders(Context c)
    {
        if (c.KnownFolders.Count == 0) return;
        try
        {
            using var hive = Hive(true);
            using var key = hive.OpenSubKey(InstallerFoldersKey);
            if (key == null) return;
            foreach (var name in key.GetValueNames())
                if (UnderKnown(c, name.TrimEnd('\\')) && !Directory.Exists(name))
                    Add(c, new LeftoverItem { Kind = LeftoverKind.RegistryValue, IsHklm = true, Target = InstallerFoldersKey, ValueName = name, Score = 6, Reason = "folder Windows Installer milik aplikasi yang sudah terhapus" });
        }
        catch { }
    }

    // ------------------------------------------------------------------ penghapusan

    private static readonly HashSet<string> ProtectedSoftwareKeys = new(StringComparer.OrdinalIgnoreCase)
    {
        "Microsoft", "Classes", "Policies", "Wow6432Node", "Windows", "RegisteredApplications", "Clients", "ODBC",
    };

    private static readonly string[] DeletableValueParents =
        new[] { RunKey, RunKeyWow, @"Software\RegisteredApplications", InstallerFoldersKey }.Concat(ExeTraceKeys.Select(k => k.Path)).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();

    /// <summary>Hanya Software\&lt;vendor&gt;\…, versi WOW6432Node/VirtualStore-nya, App Paths\&lt;exe&gt;, dan Classes\Applications\&lt;exe&gt;.</summary>
    internal static bool IsDeletableKey(string path)
    {
        var s = path.Trim('\\').Split('\\');
        if (s.Length < 2 || s.Any(x => x.Length == 0 || x == "..") || !s[0].Equals("Software", StringComparison.OrdinalIgnoreCase)) return false;
        var rest = string.Join('\\', s[1..]);
        foreach (var prefix in new[] { @"Classes\VirtualStore\MACHINE\SOFTWARE\WOW6432Node\", @"Classes\VirtualStore\MACHINE\SOFTWARE\", @"WOW6432Node\" })
            if (rest.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                return IsDeletableKey("Software\\" + rest[prefix.Length..]);
        if (s.Length == 6 && rest.StartsWith(@"Microsoft\Windows\CurrentVersion\App Paths\", StringComparison.OrdinalIgnoreCase)) return true;
        if (s.Length == 6 && rest.StartsWith(@"Microsoft\Windows\CurrentVersion\Uninstall\", StringComparison.OrdinalIgnoreCase)) return true;
        if (s.Length == 4 && rest.StartsWith(@"Classes\Applications\", StringComparison.OrdinalIgnoreCase)) return true;
        if (s.Length == 3 && s[1].Equals("Classes", StringComparison.OrdinalIgnoreCase)) return IsDeletableProgId(s[2]);
        return !ProtectedSoftwareKeys.Contains(s[1]);
    }

    /// <summary>Menghapus satu leftover. File/folder -> Recycle Bin; registry/service -> cadangan .reg; task -> cadangan .xml.</summary>
    public static bool TryRemove(LeftoverItem item, out string error)
    {
        error = "";
        try
        {
            switch (item.Kind)
            {
                case LeftoverKind.RegistryKey: return RemoveRegistryKey(item, out error);
                case LeftoverKind.RegistryValue: return RemoveRegistryValue(item, out error);
                case LeftoverKind.ScheduledTask: return RemoveTask(item, out error);
                case LeftoverKind.Service: return RemoveService(item, out error);
            }

            if (PathGuard.IsProtected(item.Target)) { error = "Folder ini dilindungi dan tidak boleh dihapus."; return false; }
            if (!File.Exists(item.Target) && !Directory.Exists(item.Target)) return true;
            // Diperiksa ulang tepat sebelum dihapus: junction/symlink bisa dipasang setelah pemindaian.
            if (IsReparsePoint(item.Target)) { error = "Lokasi ini berupa junction/symlink sehingga dilewati demi keamanan."; return false; }
            var ok = RecycleBinService.TrySend(item.Target, out var err);
            error = err ?? "";
            return ok;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            return false;
        }
    }

    private static string BackupFile(string label, string extension)
    {
        Directory.CreateDirectory(AppPaths.RegistryBackupDirectory);
        var safe = Regex.Replace(label, @"[^\w\-]+", "_");
        if (safe.Length > 120) safe = safe[..120];
        return Path.Combine(AppPaths.RegistryBackupDirectory, $"{DateTime.Now:yyyyMMdd-HHmmss}-{Guid.NewGuid():N}-{safe}{extension}");
    }

    private static bool ExportKey(bool hklm, string subKey, out string error)
    {
        var backup = BackupFile((hklm ? "HKLM-" : "HKCU-") + subKey, ".reg");
        var (code, output) = SystemTool.Run("reg.exe", 30000, "export", (hklm ? "HKLM\\" : "HKCU\\") + subKey, backup, "/y", "/reg:64");
        error = code == 0 && File.Exists(backup) ? "" : "Cadangan registry gagal dibuat, item tidak dihapus. " + output;
        return error.Length == 0;
    }

    private static bool RemoveRegistryKey(LeftoverItem item, out string error)
    {
        error = "";
        if (!IsDeletableKey(item.Target)) { error = "Key registry ini berada di luar area yang diizinkan."; return false; }
        using var hive = Hive(item.IsHklm);
        using (var existing = hive.OpenSubKey(item.Target))
            if (existing == null) return true;
        if (!ExportKey(item.IsHklm, item.Target, out error)) return false;

        var split = item.Target.LastIndexOf('\\');
        using var parent = hive.OpenSubKey(item.Target[..split], writable: true);
        if (parent == null) return true;
        try
        {
            parent.DeleteSubKeyTree(item.Target[(split + 1)..], throwOnMissingSubKey: false);
            return true;
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or System.Security.SecurityException)
        {
            error = "Butuh hak Administrator untuk menghapus key ini.";
            return false;
        }
    }

    private static bool RemoveRegistryValue(LeftoverItem item, out string error)
    {
        error = "";
        if (!DeletableValueParents.Contains(item.Target, StringComparer.OrdinalIgnoreCase)) { error = "Value registry ini berada di luar area yang diizinkan."; return false; }
        using var hive = Hive(item.IsHklm);
        using (var existing = hive.OpenSubKey(item.Target))
            if (existing?.GetValue(item.ValueName) == null) return true;
        if (!ExportKey(item.IsHklm, item.Target, out error)) return false;
        try
        {
            using (var key = hive.OpenSubKey(item.Target, writable: true)) key?.DeleteValue(item.ValueName, throwOnMissingValue: false);
            // Status aktif/nonaktif auto-start yang disimpan Windows untuk value Run yang sama.
            if (item.Target.EndsWith(@"\Run", StringComparison.OrdinalIgnoreCase))
                foreach (var approved in new[] { @"Software\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\Run", @"Software\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\Run32" })
                {
                    using var key = hive.OpenSubKey(approved, writable: true);
                    if (key?.GetValue(item.ValueName) != null && ExportKey(item.IsHklm, approved, out _)) key.DeleteValue(item.ValueName, false);
                }
            return true;
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or System.Security.SecurityException)
        {
            error = "Butuh hak Administrator untuk menghapus value ini.";
            return false;
        }
    }

    private static bool RemoveTask(LeftoverItem item, out string error)
    {
        error = "";
        if (!item.Target.StartsWith('\\') || item.Target.StartsWith(@"\Microsoft\", StringComparison.OrdinalIgnoreCase) || item.Target.Contains('"'))
        {
            error = "Task ini tidak boleh dihapus.";
            return false;
        }
        var (code, xml) = SystemTool.Run("schtasks.exe", 30000, "/Query", "/TN", item.Target, "/XML");
        if (code != 0)
        {
            error = "Task tidak dapat dibaca (mungkin sudah terhapus atau butuh hak Administrator): " + xml;
            return false;
        }
        File.WriteAllText(BackupFile("task-" + item.Target, ".xml"), xml, Encoding.Unicode);
        var (deleted, output) = SystemTool.Run("schtasks.exe", 30000, "/Delete", "/TN", item.Target, "/F");
        if (deleted != 0) error = "Gagal menghapus task: " + output;
        return deleted == 0;
    }

    private static bool RemoveService(LeftoverItem item, out string error)
    {
        error = "";
        var service = WindowsServices.GetWin32Services().FirstOrDefault(s => s.Name.Equals(item.Target, StringComparison.OrdinalIgnoreCase));
        if (service == null) return true;
        if (PathGuard.IsUnder(service.Executable, Environment.GetFolderPath(Environment.SpecialFolder.Windows)))
        {
            error = "Service Windows tidak boleh dihapus.";
            return false;
        }
        if (!Admin.IsAdministrator)
        {
            error = "Menghapus service butuh hak Administrator.";
            return false;
        }
        if (!ExportKey(true, WindowsServices.ServicesKey + "\\" + service.Name, out error)) return false;
        SystemTool.Run("sc.exe", 30000, "stop", service.Name);
        var (code, output) = SystemTool.Run("sc.exe", 30000, "delete", service.Name);
        if (code != 0) error = "Gagal menghapus service: " + output;
        return code == 0;
    }
}
