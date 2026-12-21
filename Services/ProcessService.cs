using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;

namespace ZidWindowsApps;

public static class ProcessService
{
    private static readonly HashSet<string> SystemNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "System", "Registry", "Memory Compression", "Secure System", "Idle", "System Idle Process",
    };

    // Menghentikan proses ini membuat Windows crash / logout paksa. Selalu ditolak.
    private static readonly HashSet<string> CriticalNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "System", "Registry", "smss", "csrss", "wininit", "winlogon", "services", "lsass", "lsm",
        "svchost", "dwm", "fontdrvhost", "Memory Compression", "Secure System",
    };

    private static readonly ConcurrentDictionary<string, string> PublisherCache = new(StringComparer.OrdinalIgnoreCase);
    private static readonly object CpuGate = new();
    private static Dictionary<(int Id, long Start), (TimeSpan Cpu, DateTime At)> _cpuSamples = new();

    private const uint ProcessQueryLimitedInformation = 0x1000;

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr OpenProcess(uint access, bool inherit, int pid);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(IntPtr handle);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool QueryFullProcessImageNameW(IntPtr process, int flags, StringBuilder text, ref int size);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool TerminateProcess(IntPtr process, uint exitCode);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern uint WaitForSingleObject(IntPtr handle, uint milliseconds);

    private const uint ProcessTerminate = 0x0001, Synchronize = 0x00100000, WaitObject0 = 0;

    /// <summary>Jauh lebih andal daripada Process.MainModule (tidak gagal pada proses 32/64-bit lain atau tanpa hak penuh).</summary>
    public static string GetImagePath(int pid)
    {
        var handle = OpenProcess(ProcessQueryLimitedInformation, false, pid);
        if (handle == IntPtr.Zero) return "";
        try { return GetImagePath(handle); }
        finally { CloseHandle(handle); }
    }

    private static string GetImagePath(IntPtr handle)
    {
        var sb = new StringBuilder(1024);
        int size = sb.Capacity;
        return QueryFullProcessImageNameW(handle, 0, sb, ref size) ? sb.ToString() : "";
    }

    private static string GetPublisher(string path)
    {
        if (string.IsNullOrEmpty(path)) return "";
        return PublisherCache.GetOrAdd(path, p =>
        {
            try { return FileVersionInfo.GetVersionInfo(p).CompanyName ?? ""; }
            catch { return ""; }
        });
    }

    public static List<ProcessInfo> GetProcesses(bool includeSystem)
    {
        var windows = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        var now = DateTime.UtcNow;
        var cpuCores = Math.Max(1, Environment.ProcessorCount);
        var result = new List<ProcessInfo>();
        var newSamples = new Dictionary<(int, long), (TimeSpan, DateTime)>();
        Dictionary<(int Id, long Start), (TimeSpan Cpu, DateTime At)> previous;
        lock (CpuGate) previous = _cpuSamples;

        foreach (var process in Process.GetProcesses())
        {
            using (process)
            {
                try
                {
                    if (process.Id == 0) continue;
                    var name = process.ProcessName;
                    var path = GetImagePath(process.Id);

                    DateTime? start = null;
                    try { start = process.StartTime; } catch { }

                    double cpu = 0;
                    try
                    {
                        var total = process.TotalProcessorTime;
                        var key = (process.Id, start?.Ticks ?? 0L);
                        newSamples[key] = (total, now);
                        if (previous.TryGetValue(key, out var old))
                        {
                            var wall = (now - old.At).TotalSeconds;
                            if (wall > 0.2)
                                cpu = Math.Clamp((total - old.Cpu).TotalSeconds / (wall * cpuCores) * 100.0, 0, 100);
                        }
                    }
                    catch { }

                    bool isSystem = SystemNames.Contains(name) ||
                                    (path.Length > 0 && PathGuard.IsUnder(path, windows));
                    bool isProtected = path.Length == 0 && !isSystem;
                    if (!includeSystem && (isSystem || isProtected)) continue;

                    result.Add(new ProcessInfo
                    {
                        Id = process.Id,
                        Name = name,
                        MemoryBytes = process.WorkingSet64,
                        Cpu = cpu,
                        Path = path,
                        Publisher = GetPublisher(path),
                        StartTime = start,
                        IsSystem = isSystem,
                    });
                }
                catch { /* proses berakhir saat dibaca */ }
            }
        }

        lock (CpuGate) _cpuSamples = newSamples!; // sampel proses yang sudah mati ikut terbuang
        return result.OrderByDescending(p => p.MemoryBytes).ToList();
    }

    public static bool IsCritical(ProcessInfo info) => CriticalNames.Contains(info.Name);

    /// <summary>
    /// Force kill (TerminateProcess) tanpa meminta proses menutup diri. tree=true: beserta seluruh proses anaknya.
    /// Melempar InvalidOperationException/TimeoutException dengan pesan yang bisa ditampilkan.
    /// </summary>
    public static void Kill(ProcessInfo info, bool tree)
    {
        if (IsCritical(info))
            throw new InvalidOperationException($"'{info.Name}' adalah proses inti Windows. Menghentikannya dapat membuat Windows crash, jadi ditolak.");
        if (info.Id == Environment.ProcessId)
            throw new InvalidOperationException("Aplikasi ini tidak bisa menghentikan dirinya sendiri dari daftar proses.");

        Process process;
        try { process = Process.GetProcessById(info.Id); }
        catch (ArgumentException) { return; } // sudah berhenti

        using (process)
        {
            try
            {
                if (process.HasExited) return;
                if (!process.ProcessName.Equals(info.Name, StringComparison.OrdinalIgnoreCase) ||
                    (info.StartTime.HasValue && Math.Abs((process.StartTime - info.StartTime.Value).TotalSeconds) > 2))
                    throw new InvalidOperationException("PID ini sudah dipakai proses lain. Refresh daftar lalu coba lagi.");
            }
            catch (Win32Exception) { } // waktu mulai tidak terbaca tanpa hak penuh; nama sudah cocok
        }
        ForceKill(info.Id, tree, info.Name);
    }

    private static readonly Lazy<bool> DebugMode = new(() =>
    {
        try { Process.EnterDebugMode(); return true; }
        catch { return false; }
    });

    private static bool HasExited(int pid)
    {
        try
        {
            using var p = Process.GetProcessById(pid);
            return p.HasExited;
        }
        catch (ArgumentException) { return true; }
        catch (InvalidOperationException) { return true; }
    }

    /// <summary>TerminateProcess langsung; bila akses ditolak dicoba lagi lewat taskkill /F. Menunggu sampai 5 detik.</summary>
    private static void ForceKill(int pid, bool tree, string name)
    {
        // SeDebugPrivilege memungkinkan admin menghentikan proses milik akun lain/SYSTEM.
        if (Admin.IsAdministrator) _ = DebugMode.Value;

        Exception? failure = null;
        try
        {
            using var process = Process.GetProcessById(pid);
            process.Kill(entireProcessTree: tree);
            if (process.WaitForExit(5000)) return;
        }
        catch (ArgumentException) { return; }
        catch (InvalidOperationException) when (HasExited(pid)) { return; }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException or AggregateException) { failure = ex; }

        if (HasExited(pid)) return;
        var (code, output) = tree
            ? SystemTool.Run("taskkill.exe", 10000, "/F", "/T", "/PID", pid.ToString())
            : SystemTool.Run("taskkill.exe", 10000, "/F", "/PID", pid.ToString());
        for (int i = 0; i < 25 && !HasExited(pid); i++) System.Threading.Thread.Sleep(200);
        if (HasExited(pid)) return;

        throw code != 0 || failure is Win32Exception
            ? new InvalidOperationException($"Akses ditolak saat menghentikan '{name}'. Jalankan aplikasi sebagai Administrator lalu coba lagi. ({(output.Length > 0 ? output : failure?.Message)})")
            : new TimeoutException($"'{name}' belum berhenti setelah dihentikan paksa.");
    }

    /// <summary>
    /// Menghentikan paksa (beserta tree) semua proses yang file exe-nya berada di salah satu folder.
    /// Proses inti Windows dan aplikasi ini sendiri dilewati. Mengembalikan nama proses yang gagal dihentikan.
    /// allow: bila diisi, hanya proses yang lolos yang dihentikan, tanpa tree (proses anak bisa saja berhak lebih tinggi).
    /// Pemeriksaan dan penghentian memakai handle yang sama, jadi PID yang dipakai ulang tidak ikut terhenti.
    /// </summary>
    public static List<string> KillProcessesUnder(IEnumerable<string> folders, Func<IntPtr, bool>? allow = null)
    {
        var roots = folders.Where(f => !string.IsNullOrWhiteSpace(f) && !PathGuard.IsProtected(f)).ToList();
        var failed = new List<string>();
        if (roots.Count == 0) return failed;

        foreach (var p in Process.GetProcesses())
        {
            using (p)
            {
                string name;
                try
                {
                    if (p.Id == Environment.ProcessId || p.Id == 0) continue;
                    name = p.ProcessName;
                    if (CriticalNames.Contains(name)) continue;
                    var path = GetImagePath(p.Id);
                    if (path.Length == 0 || !roots.Any(r => PathGuard.IsUnder(path, r))) continue;
                }
                catch { continue; }

                try
                {
                    if (allow == null) ForceKill(p.Id, tree: true, name);
                    else KillIfAllowed(p.Id, roots, allow);
                }
                catch (Exception ex) { failed.Add($"{name} (PID {p.Id}): {ex.Message}"); }
            }
        }
        return failed;
    }

    private static void KillIfAllowed(int pid, List<string> roots, Func<IntPtr, bool> allow)
    {
        var handle = OpenProcess(ProcessQueryLimitedInformation | ProcessTerminate | Synchronize, false, pid);
        if (handle == IntPtr.Zero) return;
        try
        {
            var path = GetImagePath(handle);
            if (path.Length == 0 || !roots.Any(r => PathGuard.IsUnder(path, r)) || !allow(handle)) return;
            if (!TerminateProcess(handle, 1)) throw new Win32Exception();
            if (WaitForSingleObject(handle, 5000) != WaitObject0) throw new TimeoutException("Proses belum berhenti setelah dihentikan paksa.");
        }
        finally { CloseHandle(handle); }
    }
}
