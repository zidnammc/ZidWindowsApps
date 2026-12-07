using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace ZidWindowsApps;

public static class ScheduledCleanupService
{
    private const string TaskName = @"ZidWindowsApps\Scheduled Safe Cleanup";

    private static (int Code, string Text) Schtasks(params string[] args) => SystemTool.Run("schtasks.exe", 30000, args);

    private static string TaskCommand()
    {
        var (file, args) = AppPaths.LaunchCommand("--scheduled-cleanup");
        return $"\"{file}\" {args}".Trim();
    }

    /// <summary>
    /// Hak tertinggi hanya untuk program di Program Files (hanya bisa ditulis admin). Bila exe/DLL berada di folder
    /// yang bisa ditulis pengguna biasa, task HIGHEST bisa dipakai untuk menjalankan file pengganti sebagai admin.
    /// </summary>
    private static bool RunsFromProtectedFolder()
    {
        var roots = new[] { Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86) }
            .Where(r => r.Length > 0).ToList();
        var files = new List<string> { AppPaths.ExecutablePath, Path.Combine(AppContext.BaseDirectory, "ZidWindowsApps.dll") };
        return files.All(f => roots.Any(r => PathGuard.IsUnder(f, r)));
    }

    private static string Modifier(string frequency) => frequency.Trim().ToLowerInvariant() switch
    {
        "harian" or "daily" => "DAILY",
        "bulanan" or "monthly" => "MONTHLY",
        _ => "WEEKLY",
    };

    /// <summary>Membuat/menghapus tugas terjadwal. Mengembalikan hasil nyata (sebelumnya selalu dianggap sukses).</summary>
    public static (bool Ok, string Message) Configure(bool enabled, string frequency)
    {
        try
        {
            var exists = Schtasks("/Query", "/TN", TaskName).Code == 0;
            if (!enabled)
            {
                if (!exists) return (true, "Jadwal pembersihan nonaktif.");
                var del = Schtasks("/Delete", "/TN", TaskName, "/F");
                return del.Code == 0 ? (true, "Jadwal pembersihan dihapus.") : (false, "Gagal menghapus jadwal: " + del.Text);
            }

            var args = new System.Collections.Generic.List<string>
            {
                "/Create", "/F", "/TN", TaskName,
                "/TR", TaskCommand(),
                "/SC", Modifier(frequency), "/ST", "03:00",
            };
            var highest = Admin.IsAdministrator && RunsFromProtectedFolder();
            if (highest) { args.Add("/RL"); args.Add("HIGHEST"); }

            var r = Schtasks(args.ToArray());
            var note = Admin.IsAdministrator && !highest ? " Berjalan tanpa hak Administrator karena aplikasi tidak terpasang di Program Files." : "";
            return r.Code == 0
                ? (true, $"Jadwal pembersihan aktif ({frequency}, 03:00).{note}")
                : (false, "Gagal membuat jadwal: " + r.Text);
        }
        catch (Exception ex)
        {
            return (false, "Gagal mengatur jadwal: " + ex.Message);
        }
    }

    /// <summary>Dijalankan oleh Task Scheduler (--scheduled-cleanup). Hanya kategori aman; tanpa browser cache & Downloads.</summary>
    public static void RunSafeCleanup(AppSettings settings, ActivityLogger logger)
    {
        try
        {
            var service = new CleanupService(settings);
            var items = service.Scan(includeBrowserCache: false, includeDownloads: false);
            var result = service.Delete(items, scheduled: true, progress: null);
            logger.Write($"Pembersihan terjadwal: {result.Deleted} dipindahkan ke Recycle Bin ({Format.Bytes(result.FreedBytes)}), {result.Failed} gagal, {result.Skipped} dilewati.");
        }
        catch (Exception ex)
        {
            logger.Write("Pembersihan terjadwal gagal: " + ex.Message);
        }
    }
}
