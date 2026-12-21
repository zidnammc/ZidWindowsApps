using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Win32;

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

    /// <summary>
    /// Hash SHA-256 cadangan yang dibuat oleh instance Administrator. Folder cadangan ada di LocalAppData dan bisa diubah
    /// program apa pun milik pengguna, jadi hanya isi yang hash-nya tercatat di HKLM (tidak bisa ditulis pengguna biasa)
    /// yang boleh dipulihkan dengan hak Administrator.
    /// </summary>
    private const string TrustedBackupsKey = @"SOFTWARE\ZidWindowsApps\TrustedBackups";
    private const long MaxBackupBytes = 64L * 1024 * 1024;
    private const string UntrustedForAdmin = "Cadangan ini tidak dibuat oleh ZidWindowsApps versi Administrator atau isinya sudah berubah, jadi tidak dipulihkan dengan hak Administrator.";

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
        PruneTrusted();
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
                return line.Trim()[1..^1];
        return "";
    }

    private static string TaskTarget(string file) => TaskTargetFromText(File.ReadAllText(file));

    private static string TaskTargetFromText(string xml)
    {
        var match = TaskUri.Match(xml);
        return match.Success ? match.Groups[1].Value.Trim() : "";
    }

    private static string Hash(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes));

    /// <summary>File kosong baru di %WINDIR%\Temp: pengguna biasa tidak bisa mengubah atau mengganti file milik Administrator di sana.</summary>
    private static string NewStagingFile(string extension)
    {
        var path = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "Temp", "ZidWindowsApps-" + Guid.NewGuid().ToString("N") + extension);
        using (new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None)) { }
        return path;
    }

    private static void WriteBackup(string backup, byte[] bytes)
    {
        using var stream = new FileStream(backup, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        stream.Write(bytes);
    }

    /// <summary>Satu value per file cadangan: nama = path lengkap, data = SHA-256 isinya.</summary>
    private static void Trust(byte[] bytes, string backup)
    {
        using var key = Registry.LocalMachine.CreateSubKey(TrustedBackupsKey, writable: true)
                        ?? throw new IOException("Catatan cadangan tidak dapat dibuat.");
        key.SetValue(Path.GetFullPath(backup), Hash(bytes));
    }

    private static bool IsTrusted(string backup, byte[] bytes)
    {
        try
        {
            using var key = Registry.LocalMachine.OpenSubKey(TrustedBackupsKey);
            return key?.GetValue(Path.GetFullPath(backup)) is string hash && hash.Equals(Hash(bytes), StringComparison.OrdinalIgnoreCase);
        }
        catch { return false; }
    }

    private static void PruneTrusted()
    {
        if (!Admin.IsAdministrator) return;
        try
        {
            using var key = Registry.LocalMachine.OpenSubKey(TrustedBackupsKey, writable: true);
            if (key == null) return;
            foreach (var name in key.GetValueNames())
                if (!File.Exists(name))
                    key.DeleteValue(name, false);
        }
        catch { }
    }

    /// <summary>
    /// Mengekspor key registry (mis. HKLM\Software\Vendor) ke <paramref name="backup"/>. Sebagai Administrator, ekspor dibuat
    /// dulu di lokasi yang tidak bisa ditulis pengguna biasa lalu hash-nya dicatat, sebelum disalin ke folder cadangan.
    /// </summary>
    public static bool ExportRegistry(string key, string backup, out string error)
    {
        error = "";
        if (!Admin.IsAdministrator)
        {
            var (code, output) = SystemTool.Run("reg.exe", 30000, "export", key, backup, "/y", "/reg:64");
            if (code == 0 && File.Exists(backup))
            {
                if (new FileInfo(backup).Length <= MaxBackupBytes) return true;
                error = "Cadangan terlalu besar untuk dipulihkan nanti.";
                return false;
            }
            error = output;
            return false;
        }
        string? staging = null;
        try
        {
            staging = NewStagingFile(".reg");
            var (code, output) = SystemTool.Run("reg.exe", 30000, "export", key, staging, "/y", "/reg:64");
            if (code != 0)
            {
                error = output;
                return false;
            }
            if (new FileInfo(staging).Length > MaxBackupBytes)
            {
                error = "Cadangan terlalu besar untuk dipulihkan nanti.";
                return false;
            }
            var bytes = File.ReadAllBytes(staging);
            Trust(bytes, backup);
            WriteBackup(backup, bytes);
            return true;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            return false;
        }
        finally
        {
            if (staging != null) try { File.Delete(staging); } catch { }
        }
    }

    /// <summary>Menyimpan XML scheduled task (UTF-16 dengan BOM). Sebagai Administrator, hash isi yang ditulis ikut dicatat.</summary>
    public static void SaveTask(string backup, string xml)
    {
        var bytes = Encoding.Unicode.GetPreamble().Concat(Encoding.Unicode.GetBytes(xml)).ToArray();
        if (Admin.IsAdministrator) Trust(bytes, backup);
        WriteBackup(backup, bytes);
    }

    /// <summary>
    /// Memeriksa seluruh isi file .reg (bukan hanya key pertama): harus UTF-16 dengan BOM seperti hasil reg export, dan
    /// setiap key harus sama dengan atau berada di bawah key pertama. Key penghapus ([-...]) dan key lain ditolak.
    /// </summary>
    internal static bool TryReadRegistryTarget(byte[] bytes, out string target, out string error)
    {
        target = "";
        error = "Isi cadangan registry tidak dikenali.";
        if (bytes.Length < 2 || bytes.Length % 2 != 0 || bytes[0] != 0xFF || bytes[1] != 0xFE) return false;
        var text = Encoding.Unicode.GetString(bytes, 2, bytes.Length - 2);
        if (text.Contains('\0')) return false;
        var lines = text.Split('\r', '\n');
        if (!lines.FirstOrDefault(l => l.Trim().Length > 0)?.Trim().Equals("Windows Registry Editor Version 5.00", StringComparison.Ordinal) ?? true) return false;
        foreach (var raw in lines)
        {
            var line = raw.Trim();
            if (!line.StartsWith('[')) continue;
            if (!line.EndsWith(']')) return false;
            var key = line[1..^1];
            if (target.Length == 0)
            {
                if (!key.StartsWith(@"HKEY_CURRENT_USER\", StringComparison.OrdinalIgnoreCase) && !key.StartsWith(@"HKEY_LOCAL_MACHINE\", StringComparison.OrdinalIgnoreCase)) return false;
                target = key;
                continue;
            }
            if (!key.Equals(target, StringComparison.OrdinalIgnoreCase) && !key.StartsWith(target + "\\", StringComparison.OrdinalIgnoreCase))
            {
                error = "Cadangan berisi key di luar " + target + ", jadi tidak dipulihkan.";
                target = "";
                return false;
            }
        }
        if (target.Length == 0) return false;
        error = "";
        return true;
    }

    /// <summary>Sebagai Administrator, isi yang sudah diperiksa disalin ke lokasi yang tidak bisa diubah pengguna biasa sebelum dipakai.</summary>
    private static (int Code, string Output) RunOnVerifiedCopy(BackupEntry entry, byte[] bytes, string extension, Func<string, (int Code, string Output)> run)
    {
        if (!Admin.IsAdministrator) return run(entry.Path);
        var staging = NewStagingFile(extension);
        try
        {
            File.WriteAllBytes(staging, bytes);
            return run(staging);
        }
        finally
        {
            try { File.Delete(staging); } catch { }
        }
    }

    /// <summary>
    /// Memulihkan satu cadangan: .reg diimpor ulang (isi key kembali seperti saat dicadangkan), .xml dibuat ulang
    /// sebagai scheduled task. Hanya file di dalam folder cadangan yang diterima, seluruh isinya diperiksa, dan dengan hak
    /// Administrator hanya cadangan yang hash-nya tercatat saat dibuat yang dipulihkan untuk HKLM, service dan task.
    /// </summary>
    public static bool Restore(BackupEntry entry, out string error)
    {
        error = "";
        if (!File.Exists(entry.Path) || !PathGuard.IsUnder(entry.Path, AppPaths.RegistryBackupDirectory))
        {
            error = "File cadangan tidak ditemukan.";
            return false;
        }
        byte[] bytes;
        try
        {
            if (new FileInfo(entry.Path).Length > MaxBackupBytes) throw new IOException("File cadangan terlalu besar.");
            bytes = File.ReadAllBytes(entry.Path);
            if (bytes.Length > MaxBackupBytes) throw new IOException("File cadangan terlalu besar.");
        }
        catch (Exception ex)
        {
            error = "File cadangan tidak dapat dibaca: " + ex.Message;
            return false;
        }
        var trusted = IsTrusted(entry.Path, bytes);
        if (entry.IsTask)
        {
            if (!entry.Target.StartsWith('\\') || entry.Target.StartsWith(@"\Microsoft\", StringComparison.OrdinalIgnoreCase) || entry.Target.Contains('"'))
            {
                error = "Nama task di cadangan tidak valid.";
                return false;
            }
            string xml;
            using (var reader = new StreamReader(new MemoryStream(bytes), Encoding.UTF8, detectEncodingFromByteOrderMarks: true))
                xml = reader.ReadToEnd();
            if (!TaskTargetFromText(xml).Equals(entry.Target, StringComparison.Ordinal))
            {
                error = "Isi cadangan task berubah sejak daftar dimuat.";
                return false;
            }
            // Instance Administrator bisa membuat task dengan principal SYSTEM, jadi XML yang tidak tercatat ditolak.
            if (Admin.IsAdministrator && !trusted)
            {
                error = UntrustedForAdmin;
                return false;
            }
            var (code, output) = RunOnVerifiedCopy(entry, bytes, ".xml", path => SystemTool.Run("schtasks.exe", 30000, "/Create", "/TN", entry.Target, "/XML", path, "/F"));
            if (code != 0) error = "Gagal membuat ulang task: " + output;
            return code == 0;
        }
        if (!TryReadRegistryTarget(bytes, out var target, out error)) return false;
        if (!target.Equals(entry.Target, StringComparison.OrdinalIgnoreCase))
        {
            error = "Isi cadangan registry berubah sejak daftar dimuat.";
            return false;
        }
        var needsAdmin = target.StartsWith("HKEY_LOCAL_MACHINE", StringComparison.OrdinalIgnoreCase);
        if (needsAdmin && !Admin.IsAdministrator)
        {
            error = "Memulihkan key HKLM atau service butuh hak Administrator.";
            return false;
        }
        // HKCU\Software\Policies hanya bisa ditulis Administrator, jadi diperlakukan seperti HKLM, termasuk bila
        // target adalah induknya (mis. HKCU\Software) karena subkey Policies ikut diimpor.
        const string policies = @"HKEY_CURRENT_USER\Software\Policies";
        var touchesPolicies = target.Equals(policies, StringComparison.OrdinalIgnoreCase)
                              || target.StartsWith(policies + "\\", StringComparison.OrdinalIgnoreCase)
                              || policies.StartsWith(target + "\\", StringComparison.OrdinalIgnoreCase);
        if (Admin.IsAdministrator && !trusted && (needsAdmin || touchesPolicies))
        {
            error = UntrustedForAdmin;
            return false;
        }
        var (result, text) = RunOnVerifiedCopy(entry, bytes, ".reg", path => SystemTool.Run("reg.exe", 60000, "import", path, "/reg:64"));
        if (result != 0) error = "Gagal mengimpor cadangan registry: " + text;
        return result == 0;
    }
}
