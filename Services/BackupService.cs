using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;

namespace ZidWindowsApps;

/// <summary>Satu file cadangan yang dibuat sebelum key registry, service atau scheduled task dihapus.</summary>
public sealed record BackupEntry(string Path, DateTime Created, bool IsTask, string Target, long Size)
{
    public string KindText => IsTask ? "Scheduled task" : Target.StartsWith(@"HKEY_LOCAL_MACHINE\SYSTEM\", StringComparison.OrdinalIgnoreCase) ? "Service" : "Registry";
    public string CreatedText => Created.ToString("dd/MM/yyyy HH.mm");
    public string SizeText => Format.Bytes(Size);
    public bool NeedsAdmin => !IsTask && Target.StartsWith("HKEY_LOCAL_MACHINE", StringComparison.OrdinalIgnoreCase);
}

public static class BackupService
{
    /// <summary>Cadangan disimpan 30 hari, lalu dihapus otomatis saat aplikasi dibuka.</summary>
    public const int RetentionDays = 30;

    private static readonly Regex TaskUri = new(@"<URI>([^<]+)</URI>", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static IEnumerable<string> Files() =>
        Directory.Exists(AppPaths.RegistryBackupDirectory)
            ? Directory.EnumerateFiles(AppPaths.RegistryBackupDirectory).Where(f => f.EndsWith(".reg", StringComparison.OrdinalIgnoreCase) || f.EndsWith(".xml", StringComparison.OrdinalIgnoreCase))
            : Enumerable.Empty<string>();

    /// <summary>Menghapus cadangan yang lebih tua dari <paramref name="days"/> hari. Mengembalikan jumlah file yang dihapus.</summary>
    public static int CleanupOld(int days = RetentionDays)
    {
        var removed = 0;
        try
        {
            var limit = DateTime.UtcNow.AddDays(-Math.Max(1, days));
            foreach (var file in Files().ToList())
            {
                try
                {
                    if (File.GetLastWriteTimeUtc(file) >= limit) continue;
                    File.Delete(file);
                    removed++;
                }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
        }
        catch { }
        return removed;
    }

    public static List<BackupEntry> List()
    {
        var list = new List<BackupEntry>();
        foreach (var file in Files())
        {
            try
            {
                var info = new FileInfo(file);
                var isTask = file.EndsWith(".xml", StringComparison.OrdinalIgnoreCase);
                list.Add(new BackupEntry(file, info.LastWriteTime, isTask, isTask ? TaskTarget(file) : RegistryTarget(file), info.Length));
            }
            catch { }
        }
        return list.OrderByDescending(e => e.Created).ToList();
    }

    /// <summary>Key pertama di file .reg (mis. HKEY_CURRENT_USER\Software\Vendor). reg export menulis UTF-16 dengan BOM.</summary>
    private static string RegistryTarget(string file)
    {
        foreach (var line in File.ReadLines(file).Take(50))
            if (line.StartsWith('[') && line.TrimEnd().EndsWith(']'))
                return line.Trim().Trim('[', ']');
        return "";
    }

    private static string TaskTarget(string file)
    {
        var match = TaskUri.Match(File.ReadAllText(file));
        return match.Success ? match.Groups[1].Value.Trim() : "";
    }

    /// <summary>
    /// Memulihkan satu cadangan: .reg diimpor ulang (isi key kembali seperti saat dicadangkan), .xml dibuat ulang
    /// sebagai scheduled task. Hanya file di dalam folder cadangan yang diterima.
    /// </summary>
    public static bool Restore(BackupEntry entry, out string error)
    {
        error = "";
        if (!File.Exists(entry.Path) || !PathGuard.IsUnder(entry.Path, AppPaths.RegistryBackupDirectory))
        {
            error = "File cadangan tidak ditemukan.";
            return false;
        }
        if (entry.IsTask)
        {
            if (!entry.Target.StartsWith('\\') || entry.Target.StartsWith(@"\Microsoft\", StringComparison.OrdinalIgnoreCase) || entry.Target.Contains('"'))
            {
                error = "Nama task di cadangan tidak valid.";
                return false;
            }
            var (code, output) = SystemTool.Run("schtasks.exe", 30000, "/Create", "/TN", entry.Target, "/XML", entry.Path, "/F");
            if (code != 0) error = "Gagal membuat ulang task: " + output;
            return code == 0;
        }
        if (!entry.Target.StartsWith("HKEY_CURRENT_USER", StringComparison.OrdinalIgnoreCase) && !entry.Target.StartsWith("HKEY_LOCAL_MACHINE", StringComparison.OrdinalIgnoreCase))
        {
            error = "Isi cadangan registry tidak dikenali.";
            return false;
        }
        if (entry.NeedsAdmin && !Admin.IsAdministrator)
        {
            error = "Memulihkan key HKLM atau service butuh hak Administrator.";
            return false;
        }
        var (result, text) = SystemTool.Run("reg.exe", 60000, "import", entry.Path, "/reg:64");
        if (result != 0) error = "Gagal mengimpor cadangan registry: " + text;
        return result == 0;
    }
}
