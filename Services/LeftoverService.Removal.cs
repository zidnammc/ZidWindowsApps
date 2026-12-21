using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text.Json;

namespace ZidWindowsApps;

/// <summary>Hasil penghapusan beberapa leftover sekaligus.</summary>
public sealed record LeftoverRemoval(List<LeftoverItem> Removed, List<string> Failures, List<string> EmptyParents);

/// <summary>Uninstall/penghapusan leftover yang dilanjutkan setelah aplikasi dibuka ulang sebagai Administrator.</summary>
public sealed class PendingUninstall
{
    public const string PhaseUninstall = "uninstall";
    public const string PhaseLeftovers = "leftovers";

    public string Phase { get; set; } = PhaseUninstall;
    public InstalledApp App { get; set; } = new();
    public List<string> Folders { get; set; } = new();
    public List<string> Executables { get; set; } = new();
    public LeftoverScanMode Mode { get; set; } = LeftoverScanMode.Standar;
    public bool Forced { get; set; }
    public List<string> Selected { get; set; } = new();
    public string UserSid { get; set; } = "";
    public DateTime CreatedUtc { get; set; }
}

public static partial class LeftoverService
{
    // ------------------------------------------------------------------ hapus berantai

    /// <summary>
    /// Menghapus item terpilih (service dan task dulu, lalu registry, lalu file/folder). Setelah itu folder dan key
    /// induk yang menjadi kosong ikut dihapus ke atas, berhenti di akar pemindaian dan area yang dilindungi.
    /// </summary>
    public static LeftoverRemoval RemoveAll(IReadOnlyList<LeftoverItem> items, IEnumerable<InstalledApp> installed, IEnumerable<string> excluded)
    {
        var removed = new List<LeftoverItem>();
        var failures = new List<string>();
        var parents = new List<string>();
        var others = installed.Select(o => o.InstallLocation).Where(l => !string.IsNullOrWhiteSpace(l) && Path.IsPathRooted(l)).Select(PathGuard.Normalize).ToList();
        var skip = excluded.ToList();

        static int Order(LeftoverKind kind) => kind switch
        {
            LeftoverKind.Service => 0,
            LeftoverKind.ScheduledTask => 1,
            LeftoverKind.RegistryValue => 2,
            LeftoverKind.RegistryKey => 3,
            LeftoverKind.File => 4,
            _ => 5,
        };
        foreach (var item in items.OrderBy(i => Order(i.Kind)))
        {
            if (TryRemove(item, out var error)) removed.Add(item);
            else failures.Add(item.Location + ": " + error);
        }

        var roots = CascadeRoots();
        foreach (var path in removed.Where(i => i.Kind is LeftoverKind.Folder or LeftoverKind.File).Select(i => PathGuard.Normalize(i.Target)).OrderByDescending(p => p.Length))
            PruneEmptyFolders(path, roots, others, skip, parents);
        foreach (var item in removed.Where(i => i.Kind == LeftoverKind.RegistryKey).OrderByDescending(i => i.Target.Length))
            PruneEmptyKeys(item.IsHklm, item.Target, parents);
        return new LeftoverRemoval(removed, failures, parents);
    }

    /// <summary>Akar tempat sisa dicari. Folder di dalamnya boleh dihapus bila kosong; akarnya sendiri tidak pernah.</summary>
    private static List<string> CascadeRoots()
    {
        static string F(Environment.SpecialFolder f) => Environment.GetFolderPath(f);
        return FolderRoots().Concat(new[]
        {
            F(Environment.SpecialFolder.DesktopDirectory), F(Environment.SpecialFolder.CommonDesktopDirectory),
            F(Environment.SpecialFolder.StartMenu), F(Environment.SpecialFolder.CommonStartMenu),
            Path.Combine(F(Environment.SpecialFolder.ApplicationData), "Microsoft", "Internet Explorer", "Quick Launch", "User Pinned", "TaskBar"),
        }).Where(r => r.Length > 0).Select(PathGuard.Normalize).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
    }

    private static bool IsEffectivelyEmpty(string dir)
    {
        try
        {
            return !Directory.EnumerateDirectories(dir).Any() &&
                   Directory.EnumerateFiles(dir).All(f => Path.GetFileName(f) is var n && (n.Equals("desktop.ini", StringComparison.OrdinalIgnoreCase) || n.Equals("Thumbs.db", StringComparison.OrdinalIgnoreCase)));
        }
        catch { return false; }
    }

    private static void PruneEmptyFolders(string removedPath, List<string> roots, List<string> others, List<string> excluded, List<string> pruned)
    {
        var dir = Path.GetDirectoryName(removedPath);
        while (!string.IsNullOrEmpty(dir) && Directory.Exists(dir))
        {
            // Hanya di dalam akar pemindaian, tidak pernah akar itu sendiri atau induknya.
            if (!roots.Any(r => PathGuard.IsUnder(dir, r)) || roots.Any(r => PathGuard.IsUnder(r, dir))) return;
            if (PathGuard.IsProtected(dir) || PathGuard.IsExcluded(dir, excluded) || IsReparsePoint(dir)) return;
            if (others.Any(o => PathGuard.IsUnder(o, dir)) || !IsEffectivelyEmpty(dir)) return;
            if (!RecycleBinService.TrySend(dir, out _)) return;
            pruned.Add(dir);
            dir = Path.GetDirectoryName(dir);
        }
    }

    private static bool IsEmptyKey(Microsoft.Win32.RegistryKey key) =>
        key.SubKeyCount == 0 && key.GetValueNames().All(n => n.Length == 0 && key.GetValue(n) is null or string { Length: 0 });

    private static void PruneEmptyKeys(bool hklm, string removedKey, List<string> pruned)
    {
        var path = removedKey;
        while (true)
        {
            var split = path.LastIndexOf('\\');
            if (split <= 0) return;
            var parent = path[..split];
            if (!IsDeletableKey(parent)) return;
            using var hive = Hive(hklm);
            using (var key = hive.OpenSubKey(parent))
                if (key == null || !IsEmptyKey(key)) return;
            if (!ExportKey(hklm, parent, out _)) return;
            try
            {
                using var grand = hive.OpenSubKey(parent[..parent.LastIndexOf('\\')], writable: true);
                if (grand == null) return;
                grand.DeleteSubKey(parent[(parent.LastIndexOf('\\') + 1)..], throwOnMissingSubKey: false);
            }
            catch { return; }
            pruned.Add((hklm ? "HKLM\\" : "HKCU\\") + parent);
            path = parent;
        }
    }

    // ------------------------------------------------------------------ hak Administrator

    private static IEnumerable<string> AdminFolders()
    {
        static string F(Environment.SpecialFolder f) => Environment.GetFolderPath(f);
        return new[]
        {
            F(Environment.SpecialFolder.ProgramFiles), F(Environment.SpecialFolder.ProgramFilesX86), F(Environment.SpecialFolder.CommonApplicationData),
            F(Environment.SpecialFolder.CommonStartMenu), F(Environment.SpecialFolder.CommonDesktopDirectory), F(Environment.SpecialFolder.Windows),
        }.Where(f => f.Length > 0);
    }

    /// <summary>True bila item hampir pasti hanya bisa dihapus sebagai Administrator.</summary>
    public static bool NeedsAdmin(LeftoverItem item) => item.Kind switch
    {
        LeftoverKind.Service => true,
        LeftoverKind.RegistryKey or LeftoverKind.RegistryValue => item.IsHklm,
        LeftoverKind.ScheduledTask => false,
        _ => AdminFolders().Any(f => PathGuard.IsUnder(item.Target, f)),
    };

    // ------------------------------------------------------------------ lanjut sebagai Administrator

    private static readonly TimeSpan PendingLifetime = TimeSpan.FromMinutes(15);

    private static string CurrentSid()
    {
        try
        {
            using var identity = WindowsIdentity.GetCurrent();
            return identity.User?.Value ?? "";
        }
        catch { return ""; }
    }

    /// <summary>Jejak yang diambil sebelum uninstall (untuk dibawa ke instance Administrator).</summary>
    public static (List<string> Folders, List<string> Executables) GetFingerprint(InstalledApp app) =>
        Fingerprints.TryGetValue(app, out var print) ? (print.Folders.ToList(), print.Executables.ToList()) : (new List<string>(), new List<string>());

    public static void RestoreFingerprint(InstalledApp app, IEnumerable<string> folders, IEnumerable<string> executables)
    {
        var print = new UninstallFingerprint();
        // Folder dari file pending tetap divalidasi: hanya path absolut yang bukan folder wadah.
        print.Folders.AddRange(folders.Where(f => Path.IsPathRooted(f) && !PathGuard.IsProtected(f)).Select(PathGuard.Normalize).Distinct(StringComparer.OrdinalIgnoreCase));
        print.Executables.UnionWith(executables.Where(e => e.Length >= 3 && e.IndexOfAny(Path.GetInvalidFileNameChars()) < 0));
        Fingerprints.AddOrUpdate(app, print);
    }

    /// <summary>
    /// Menulis file pending dan mengembalikan SHA-256 isinya. Hash ini wajib dikirim lewat argumen command line instance
    /// Administrator (yang tidak bisa diubah program lain) karena file di LocalAppData bisa ditulis ulang tanpa hak admin.
    /// </summary>
    public static string SavePending(PendingUninstall pending)
    {
        pending.UserSid = CurrentSid();
        pending.CreatedUtc = DateTime.UtcNow;
        Directory.CreateDirectory(AppPaths.DataDirectory);
        var bytes = JsonSerializer.SerializeToUtf8Bytes(pending);
        File.WriteAllBytes(AppPaths.PendingUninstallFile, bytes);
        return Convert.ToHexString(SHA256.HashData(bytes));
    }

    public static void DeletePending()
    {
        try { File.Delete(AppPaths.PendingUninstallFile); }
        catch { }
    }

    /// <summary>
    /// Membaca lalu langsung menghapus file pending. Ditolak bila isinya tidak cocok dengan <paramref name="expectedHash"/>
    /// (hash dari argumen command line, lihat <see cref="SavePending"/>) atau lebih dari 15 menit. Isinya hanya identitas
    /// aplikasi, jejak dan centang: daftar leftover selalu dipindai ulang oleh instance yang membaca.
    /// </summary>
    public static PendingUninstall? TakePending(string? expectedHash, out string notice)
    {
        notice = "";
        try
        {
            if (!File.Exists(AppPaths.PendingUninstallFile)) return null;
            // Dibaca sekali: byte yang diperiksa hash-nya adalah byte yang sama yang dipakai.
            var bytes = File.ReadAllBytes(AppPaths.PendingUninstallFile);
            DeletePending();
            if (!MatchesHash(bytes, expectedHash)) return null;
            var pending = JsonSerializer.Deserialize<PendingUninstall>(bytes);
            if (pending == null) return null;
            var age = DateTime.UtcNow - pending.CreatedUtc;
            if (age > PendingLifetime || age < TimeSpan.FromMinutes(-1)) return null;
            if (pending.Phase is not (PendingUninstall.PhaseUninstall or PendingUninstall.PhaseLeftovers)) return null;
            if (pending.UserSid.Length > 0 && pending.UserSid != CurrentSid())
                notice = "Dibuka dengan akun Administrator lain: sisa di profil pengguna sebelumnya (AppData, HKCU) tidak terjangkau.";
            return pending;
        }
        catch
        {
            DeletePending();
            return null;
        }
    }

    private static bool MatchesHash(byte[] content, string? expectedHash)
    {
        if (string.IsNullOrEmpty(expectedHash) || expectedHash.Length != SHA256.HashSizeInBytes * 2) return false;
        byte[] expected;
        try { expected = Convert.FromHexString(expectedHash); }
        catch (FormatException) { return false; }
        return CryptographicOperations.FixedTimeEquals(SHA256.HashData(content), expected);
    }
}
