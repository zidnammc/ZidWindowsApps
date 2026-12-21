using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using Microsoft.Win32;

namespace ZidWindowsApps;

public static class InstalledAppsService
{
    private const string UninstallPath = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall";

    // Nama uninstaller yang terlalu umum untuk dipakai sebagai kata kunci pencarian leftover.
    internal static readonly HashSet<string> GenericNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "unins000", "unins001", "uninstall", "uninst", "uninstaller", "setup", "update", "msiexec", "installer", "remove", "install",
    };

    // ---------------------------------------------------------------- daftar aplikasi

    public static List<InstalledApp> GetInstalledApps()
    {
        var apps = new List<InstalledApp>();
        ReadUninstallKeys(apps, RegistryHive.LocalMachine, RegistryView.Registry64, "HKLM64");
        ReadUninstallKeys(apps, RegistryHive.LocalMachine, RegistryView.Registry32, "HKLM32");
        ReadUninstallKeys(apps, RegistryHive.CurrentUser, RegistryView.Default, "HKCU");
        apps.AddRange(ReadStoreApps());

        return apps
            .GroupBy(a => $"{a.Name}|{a.Version}|{a.Publisher}", StringComparer.OrdinalIgnoreCase)
            .Select(g => g.OrderBy(a => a.MissingUninstaller).First())
            .OrderBy(a => a.Name, StringComparer.CurrentCultureIgnoreCase)
            .ToList();
    }

    private static void ReadUninstallKeys(List<InstalledApp> apps, RegistryHive hive, RegistryView view, string tag)
    {
        try
        {
            using var baseKey = RegistryKey.OpenBaseKey(hive, view);
            using var root = baseKey.OpenSubKey(UninstallPath);
            if (root == null) return;

            foreach (var subName in root.GetSubKeyNames())
            {
                try
                {
                    using var key = root.OpenSubKey(subName);
                    if (key == null) continue;
                    var name = (key.GetValue("DisplayName") as string)?.Trim();
                    if (string.IsNullOrWhiteSpace(name)) continue;
                    if (Convert.ToInt32(key.GetValue("SystemComponent") ?? 0) == 1) continue;           // komponen sistem
                    if (!string.IsNullOrEmpty(key.GetValue("ParentKeyName") as string)) continue;        // update/patch
                    var release = key.GetValue("ReleaseType") as string;
                    if (release is "Update" or "Hotfix" or "Security Update") continue;

                    var uninstall = (key.GetValue("UninstallString") as string) ?? (key.GetValue("QuietUninstallString") as string) ?? "";
                    var app = new InstalledApp
                    {
                        Name = name,
                        Version = (key.GetValue("DisplayVersion") as string) ?? "",
                        Publisher = (key.GetValue("Publisher") as string) ?? "",
                        InstallLocation = ((key.GetValue("InstallLocation") as string) ?? "").Trim().Trim('"'),
                        DisplayIcon = (key.GetValue("DisplayIcon") as string) ?? "",
                        UninstallString = uninstall,
                        SizeBytes = long.TryParse(Convert.ToString(key.GetValue("EstimatedSize")), out var kb) && kb > 0 && kb <= long.MaxValue / 1024 ? kb * 1024 : null,
                        InstallDate = DateTime.TryParseExact(Convert.ToString(key.GetValue("InstallDate")), "yyyyMMdd", System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.None, out var date) ? date.ToString("dd/MM/yyyy") : "",
                        RegistryView = tag,
                        RegistrySubKey = UninstallPath + "\\" + subName,
                        MissingUninstaller = string.IsNullOrWhiteSpace(uninstall) || UninstallerMissing(uninstall),
                    };
                    // Entri tanpa uninstaller hanya ditampilkan bila folder instalasinya masih ada (bisa dipaksa uninstall).
                    if (string.IsNullOrWhiteSpace(uninstall) && InstallFolders(app).Count == 0) continue;
                    apps.Add(app);
                }
                catch { /* satu entri rusak tidak boleh menggagalkan daftar */ }
            }
        }
        catch { }
    }

    private static IEnumerable<InstalledApp> ReadStoreApps()
    {
        // Tanpa admin, -AllUsers ditolak; kita pakai paket milik pengguna saat ini.
        var allUsers = Admin.IsAdministrator ? "-AllUsers" : "";
        var script = $@"Get-AppxPackage {allUsers} |
Where-Object {{ -not $_.IsFramework -and -not $_.NonRemovable -and -not $_.IsResourcePackage -and $_.SignatureKind -ne 'System' }} |
ForEach-Object {{ [pscustomobject]@{{ Name=$_.Name; Version=$_.Version.ToString(); Publisher=($_.Publisher -replace '^CN=([^,]+).*','$1'); Full=$_.PackageFullName; Location=$_.InstallLocation }} }} |
ConvertTo-Json -Compress";

        var list = new List<InstalledApp>();
        try
        {
            var result = PowerShellService.Run(script, 90);
            if (!result.Success || string.IsNullOrWhiteSpace(result.Output)) return list;

            using var doc = JsonDocument.Parse(result.Output);
            var elements = doc.RootElement.ValueKind == JsonValueKind.Array
                ? doc.RootElement.EnumerateArray().ToList()
                : new List<JsonElement> { doc.RootElement };

            foreach (var e in elements)
            {
                string Get(string p) => e.TryGetProperty(p, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : "";
                var name = Get("Name");
                if (string.IsNullOrWhiteSpace(name)) continue;
                list.Add(new InstalledApp
                {
                    Name = name,
                    Version = Get("Version"),
                    Publisher = Get("Publisher"),
                    InstallLocation = Get("Location"),
                    PackageFullName = Get("Full"),
                    UninstallString = "(Microsoft Store)",
                    IsStoreApp = true,
                });
            }
        }
        catch { }
        return list;
    }

    // ---------------------------------------------------------------- uninstall

    internal static (string File, string Args) SplitCommandLine(string command)
    {
        command = Environment.ExpandEnvironmentVariables(command.Trim());
        string file, args;

        if (command.StartsWith('"'))
        {
            var end = command.IndexOf('"', 1);
            if (end > 0) { file = command[1..end]; args = command[(end + 1)..].Trim(); }
            else { file = command.Trim('"'); args = ""; }
        }
        else
        {
            // Path tanpa tanda kutip yang mengandung spasi (C:\Program Files\App\unins000.exe /S):
            // coba dari prefix TERPANJANG. Prefix terpendek dulu meniru celah "unquoted path" Windows
            // (C:\Program.exe dijalankan sebagai pengganti C:\Program Files\...).
            file = ""; args = "";
            for (int i = command.Length; i > 0; i--)
            {
                if (i != command.Length && command[i] != ' ') continue;
                var candidate = command[..i].Trim();
                if (candidate.Length == 0 || IsDriveRootFile(candidate)) continue;
                if (File.Exists(candidate)) { file = candidate; args = command[i..].Trim(); break; }
                if (File.Exists(candidate + ".exe") && !IsDriveRootFile(candidate + ".exe")) { file = candidate + ".exe"; args = command[i..].Trim(); break; }
            }
            if (file.Length == 0)
            {
                var space = command.IndexOf(' ');
                file = space < 0 ? command : command[..space];
                args = space < 0 ? "" : command[(space + 1)..].Trim();
            }
        }

        // "MsiExec /I{GUID}" membuka menu modify/repair; untuk menghapus harus /X.
        if (Path.GetFileNameWithoutExtension(file).Equals("msiexec", StringComparison.OrdinalIgnoreCase))
            args = Regex.Replace(args, @"(?<=^|\s)[/-]I(?=\s*\{)", "/X", RegexOptions.IgnoreCase);

        return (file, args);
    }

    /// <summary>File langsung di root drive (C:\x.exe): bukan lokasi uninstaller yang sah.</summary>
    private static bool IsDriveRootFile(string path)
    {
        try
        {
            var dir = Path.GetDirectoryName(Path.GetFullPath(path));
            return dir != null && dir.Equals(Path.GetPathRoot(dir), StringComparison.OrdinalIgnoreCase);
        }
        catch { return true; }
    }

    private static Process? StartUninstallProcess(InstalledApp app)
    {
        var (file, args) = SplitCommandLine(app.UninstallString);
        if (string.IsNullOrWhiteSpace(file)) throw new InvalidOperationException("Perintah uninstall tidak ditemukan.");

        // Nama tanpa path (MsiExec.exe, rundll32) hanya dicari di System32, bukan di folder kerja/PATH.
        if (!Path.IsPathRooted(file))
        {
            var system = Path.Combine(Environment.SystemDirectory, Path.HasExtension(file) ? file : file + ".exe");
            if (file.IndexOfAny(new[] { '\\', '/' }) >= 0 || !File.Exists(system))
                throw new InvalidOperationException($"Perintah uninstall tidak memakai path lengkap: {file}");
            file = system;
        }
        if (!File.Exists(file)) throw new FileNotFoundException($"Uninstaller tidak ditemukan: {file}");
        if (IsDriveRootFile(file)) throw new InvalidOperationException($"Uninstaller di root drive ditolak: {file}");

        // Entri HKCU bisa ditulis program apa pun tanpa hak admin: jangan pernah dijalankan dengan token Administrator,
        // baik lewat permintaan elevasi maupun karena mewarisi token instance Admin ini.
        var workingDirectory = Path.GetDirectoryName(file) ?? "";
        if (IsUserEntry(app) && Admin.IsAdministrator) return DesktopUser.Start(file, args, workingDirectory);
        var elevate = !Admin.IsAdministrator && app.RegistryView.StartsWith("HKLM", StringComparison.Ordinal);
        var psi = new ProcessStartInfo(file, args)
        {
            UseShellExecute = true,
            Verb = elevate ? "runas" : "",
            WorkingDirectory = workingDirectory,
        };
        return Process.Start(psi);
    }

    /// <summary>Entri uninstall per-pengguna (HKCU): isinya bisa diubah program apa pun milik pengguna tanpa hak admin.</summary>
    private static bool IsUserEntry(InstalledApp app) => app.RegistryView == "HKCU";

    public static bool IsStillInstalled(InstalledApp app)
    {
        if (app.IsStoreApp)
        {
            // Data paket yang masih terpasang bukan leftover: anggap masih terpasang bila pemeriksaan gagal.
            var allUsers = Admin.IsAdministrator ? " -AllUsers" : "";
            var r = PowerShellService.Run($"@(Get-AppxPackage -Name {PowerShellService.Quote(app.Name)}{allUsers}).Count", 60);
            return !r.Success || !int.TryParse(r.Output.Trim(), out var count) || count > 0;
        }
        try
        {
            var (hive, view) = app.RegistryView switch
            {
                "HKCU" => (RegistryHive.CurrentUser, RegistryView.Default),
                "HKLM32" => (RegistryHive.LocalMachine, RegistryView.Registry32),
                _ => (RegistryHive.LocalMachine, RegistryView.Registry64),
            };
            using var baseKey = RegistryKey.OpenBaseKey(hive, view);
            using var key = baseKey.OpenSubKey(app.RegistrySubKey);
            return key != null;
        }
        catch { return true; }
    }

    /// <summary>
    /// Folder instalasi yang benar-benar ada. Bila InstallLocation kosong, diturunkan dari DisplayIcon atau lokasi
    /// uninstaller (bukan msiexec, folder Windows, Common Files, atau cache installer).
    /// existingOnly=false: juga folder yang sudah terhapus (untuk mencari referensi sisa setelah uninstall).
    /// </summary>
    public static List<string> InstallFolders(InstalledApp app, bool existingOnly = true)
    {
        var result = new List<string>();
        void Add(string? dir)
        {
            if (string.IsNullOrWhiteSpace(dir)) return;
            dir = PathGuard.Normalize(dir);
            if (!Path.IsPathRooted(dir) || (existingOnly && !Directory.Exists(dir)) || PathGuard.IsProtected(dir) || IsSharedLocation(dir)) return;
            if (!result.Any(r => PathGuard.IsUnder(dir, r))) result.Add(dir);
        }

        Add(app.InstallLocation);
        if (app.IsStoreApp || result.Count > 0) return result;

        var icon = app.DisplayIcon.Trim();
        var comma = icon.LastIndexOf(',');
        if (comma > 2 && int.TryParse(icon[(comma + 1)..].Trim(), out _)) icon = icon[..comma];
        icon = Environment.ExpandEnvironmentVariables(icon.Trim().Trim('"'));
        if (icon.Length > 0 && Path.IsPathRooted(icon) && (!existingOnly || File.Exists(icon))) Add(Path.GetDirectoryName(icon));
        if (result.Count > 0) return result;

        var file = SplitCommandLine(app.UninstallString).File;
        if (!Path.IsPathRooted(file) || Path.GetFileNameWithoutExtension(file).Equals("msiexec", StringComparison.OrdinalIgnoreCase)) return result;
        var folder = Path.GetDirectoryName(file);
        // ...\App\uninstall\unins000.exe -> folder aplikasinya ...\App
        if (folder != null && GenericNames.Contains(Path.GetFileName(folder))) folder = Path.GetDirectoryName(folder);
        Add(folder);
        return result;
    }

    private static bool IsSharedLocation(string dir)
    {
        var data = Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData);
        var shared = new[]
        {
            Environment.GetFolderPath(Environment.SpecialFolder.CommonProgramFiles),
            Environment.GetFolderPath(Environment.SpecialFolder.CommonProgramFilesX86),
            Path.Combine(data, "Package Cache"),
            Path.Combine(data, "Microsoft"),
        };
        return shared.Any(s => s.Length > 0 && PathGuard.IsUnder(dir, s));
    }

    private static bool UninstallerMissing(string command)
    {
        var file = SplitCommandLine(command).File;
        if (string.IsNullOrWhiteSpace(file) || Path.GetFileNameWithoutExtension(file).Equals("msiexec", StringComparison.OrdinalIgnoreCase)) return false;
        return Path.IsPathRooted(file) ? !File.Exists(file) : !File.Exists(Path.Combine(Environment.SystemDirectory, Path.HasExtension(file) ? file : file + ".exe"));
    }

    /// <summary>
    /// Persiapan paksa uninstall (tanpa uninstaller bawaan): ambil jejak aplikasi lalu hentikan service dan prosesnya.
    /// Sisa (folder instalasi, registry, entri uninstall) kemudian dicari dengan LeftoverService.Find(forced: true).
    /// </summary>
    public static void PrepareForcedUninstall(InstalledApp app, IProgress<UninstallStage>? progress = null)
    {
        progress?.Report(UninstallStage.Fingerprint);
        LeftoverService.CaptureFingerprint(app);
        progress?.Report(UninstallStage.StopProcesses);
        StopRelatedProcesses(app);
    }

    /// <summary>
    /// Aplikasi portabel dari folder pilihan pengguna. Folder milik Windows/wadah ditolak. Bila folder itu adalah folder
    /// instalasi aplikasi yang terdaftar, aplikasi terdaftar itu yang dikembalikan.
    /// </summary>
    public static InstalledApp? FromFolder(string folder, IEnumerable<InstalledApp> installed, out string error)
    {
        error = "";
        var dir = PathGuard.Normalize(folder);
        if (!Directory.Exists(dir)) { error = "Folder tidak ditemukan."; return null; }
        if (PathGuard.IsProtected(dir) || LeftoverService.IsReparsePoint(dir) || IsSharedLocation(dir))
        {
            error = "Folder ini milik Windows atau folder wadah, jadi tidak bisa dipaksa uninstall.";
            return null;
        }
        var registered = installed.FirstOrDefault(a => !a.IsStoreApp && InstallFolders(a).Any(f => f.Equals(dir, StringComparison.OrdinalIgnoreCase)));
        if (registered != null) return registered;
        var publisher = "";
        try
        {
            var options = new EnumerationOptions { RecurseSubdirectories = true, MaxRecursionDepth = 1, IgnoreInaccessible = true, AttributesToSkip = FileAttributes.ReparsePoint };
            var exe = Directory.EnumerateFiles(dir, "*.exe", options).FirstOrDefault();
            if (exe != null) publisher = FileVersionInfo.GetVersionInfo(exe).CompanyName ?? "";
        }
        catch { }
        return new InstalledApp { Name = Path.GetFileName(dir), Publisher = publisher.Trim(), InstallLocation = dir, IsPortable = true, MissingUninstaller = true };
    }

    /// <summary>Menghentikan service milik aplikasi lalu force kill semua proses yang berjalan dari folder instalasinya.</summary>
    private static void StopRelatedProcesses(InstalledApp app)
    {
        var folders = InstallFolders(app);
        if (folders.Count == 0) return;
        // Folder dari entri HKCU tidak tepercaya (bisa menunjuk ke folder produk lain): service tidak dihentikan dan hanya
        // proses yang juga bisa dihentikan pengguna tanpa hak admin yang dihentikan.
        var userEntry = IsUserEntry(app);
        if (!userEntry)
        {
            foreach (var service in WindowsServices.GetWin32Services().Where(s => folders.Any(f => PathGuard.IsUnder(s.Executable, f))))
                SystemTool.Run("sc.exe", 15000, "stop", service.Name);
        }
        var failed = ProcessService.KillProcessesUnder(folders, userEntry ? DesktopUser.CanControl : null);
        if (failed.Count > 0) App.Logger.Write("Uninstall: proses gagal dihentikan: " + string.Join("; ", failed));
    }

    /// <summary>Menjalankan uninstaller dan memverifikasi hasilnya. Panggil dari background thread.</summary>
    public static UninstallOutcome UninstallFully(InstalledApp app, IProgress<UninstallStage>? progress = null)
    {
        if (app.IsStoreApp)
        {
            progress?.Report(UninstallStage.Uninstaller);
            var allUsers = Admin.IsAdministrator ? " -AllUsers" : "";
            var r = PowerShellService.Run($"$ErrorActionPreference='Stop'; Remove-AppxPackage -Package {PowerShellService.Quote(app.PackageFullName)}{allUsers}", 300);
            return r.Success
                ? new UninstallOutcome(true, true, "Aplikasi Store dihapus.")
                : new UninstallOutcome(true, false, string.IsNullOrWhiteSpace(r.Combined) ? "Gagal menghapus aplikasi Store." : r.Combined);
        }

        progress?.Report(UninstallStage.Fingerprint);
        LeftoverService.CaptureFingerprint(app);
        progress?.Report(UninstallStage.StopProcesses);
        StopRelatedProcesses(app);

        progress?.Report(UninstallStage.Uninstaller);
        try
        {
            using var process = StartUninstallProcess(app);
            process?.WaitForExit(5 * 60 * 1000);
        }
        catch (Win32Exception ex) when (ex.NativeErrorCode == 1223)
        {
            return new UninstallOutcome(false, false, "Permintaan izin Administrator dibatalkan.");
        }

        // Banyak uninstaller meluncurkan proses lain lalu langsung selesai: tunggu sampai entri registry benar-benar hilang.
        progress?.Report(UninstallStage.Verify);
        for (int i = 0; i < 45; i++)
        {
            if (!IsStillInstalled(app)) return new UninstallOutcome(true, true, "Aplikasi sudah terhapus.");
            Thread.Sleep(2000);
        }
        return new UninstallOutcome(true, false, "Aplikasi masih terdaftar. Uninstall mungkin dibatalkan atau belum selesai.");
    }
}
