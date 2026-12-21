using System;
using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text;

namespace ZidWindowsApps;

/// <summary>
/// Hak pengguna desktop (token explorer.exe) untuk perintah yang berasal dari data yang bisa ditulis tanpa hak admin,
/// misalnya entri uninstall HKCU. Saat ZidWindowsApps berjalan sebagai Administrator, perintah seperti itu tidak boleh
/// mewarisi token Administrator.
/// </summary>
public static class DesktopUser
{
    private const uint ProcessQueryLimitedInformation = 0x1000;
    private const uint TokenAssignPrimary = 0x0001, TokenDuplicate = 0x0002, TokenQuery = 0x0008, TokenAdjustDefault = 0x0080, TokenAdjustSessionId = 0x0100;
    private const int TokenUserClass = 1, TokenElevationClass = 20;
    private const int SecurityImpersonation = 2, TokenPrimary = 1;

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct StartupInfo
    {
        public int cb;
        public string? lpReserved, lpDesktop, lpTitle;
        public int dwX, dwY, dwXSize, dwYSize, dwXCountChars, dwYCountChars, dwFillAttribute, dwFlags;
        public short wShowWindow, cbReserved2;
        public IntPtr lpReserved2, hStdInput, hStdOutput, hStdError;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ProcessInformation
    {
        public IntPtr hProcess, hThread;
        public int dwProcessId, dwThreadId;
    }

    [DllImport("user32.dll")]
    private static extern IntPtr GetShellWindow();

    [DllImport("user32.dll", SetLastError = true)]
    private static extern uint GetWindowThreadProcessId(IntPtr window, out int pid);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr OpenProcess(uint access, bool inherit, int pid);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(IntPtr handle);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool OpenProcessToken(IntPtr process, uint access, out IntPtr token);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool DuplicateTokenEx(IntPtr token, uint access, IntPtr attributes, int level, int type, out IntPtr newToken);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool GetTokenInformation(IntPtr token, int infoClass, IntPtr info, int length, out int returned);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool CreateProcessWithTokenW(IntPtr token, int logonFlags, string? application, StringBuilder commandLine,
        int creationFlags, IntPtr environment, string? currentDirectory, ref StartupInfo startup, out ProcessInformation info);

    /// <summary>
    /// Menjalankan program dengan token shell milik pengguna yang sama (tidak dielevasi bila UAC aktif).
    /// Ditolak bila shell tidak ditemukan atau milik akun lain (mis. Admin dijalankan dengan akun berbeda).
    /// </summary>
    public static Process? Start(string file, string args, string workingDirectory)
    {
        var shell = OpenShellToken(TokenDuplicate | TokenQuery);
        if (shell == IntPtr.Zero)
            throw new InvalidOperationException("Uninstaller aplikasi per-pengguna (HKCU) tidak dijalankan dengan hak Administrator, dan sesi Windows pengguna ini tidak ditemukan. Jalankan uninstall dari ZidWindowsApps tanpa mode Admin.");

        IntPtr token = IntPtr.Zero;
        try
        {
            if (!DuplicateTokenEx(shell, TokenQuery | TokenDuplicate | TokenAssignPrimary | TokenAdjustDefault | TokenAdjustSessionId,
                    IntPtr.Zero, SecurityImpersonation, TokenPrimary, out token))
                throw new Win32Exception();

            var commandLine = new StringBuilder("\"" + file + "\"" + (args.Length > 0 ? " " + args : ""));
            var startup = new StartupInfo { cb = Marshal.SizeOf<StartupInfo>() };
            if (!CreateProcessWithTokenW(token, 0, file, commandLine, 0, IntPtr.Zero,
                    workingDirectory.Length > 0 ? workingDirectory : null, ref startup, out var info))
                throw new Win32Exception();
            try
            {
                // Handle proses masih terbuka, jadi PID ini belum bisa dipakai ulang proses lain.
                try { return Process.GetProcessById(info.dwProcessId); }
                catch (ArgumentException) { return null; } // sudah selesai
            }
            finally
            {
                CloseHandle(info.hThread);
                CloseHandle(info.hProcess);
            }
        }
        finally
        {
            if (token != IntPtr.Zero) CloseHandle(token);
            CloseHandle(shell);
        }
    }

    /// <summary>
    /// Proses milik pengguna ini yang juga bisa dihentikan tanpa hak Administrator: bukan milik akun lain/SYSTEM dan tidak
    /// dielevasi (kecuali shell pengguna sendiri berjalan elevated, yaitu UAC nonaktif).
    /// </summary>
    /// <param name="process">Handle proses (minimal PROCESS_QUERY_LIMITED_INFORMATION) yang juga dipakai untuk menghentikannya.</param>
    public static bool CanControl(IntPtr process)
    {
        if (!OpenProcessToken(process, TokenQuery, out var token)) return false;
        try
        {
            if (TokenUser(token) is not { } owner || owner != WindowsIdentity.GetCurrent().User) return false;
            if (!IsElevated(token)) return true;
        }
        finally { CloseHandle(token); }

        var shell = OpenShellToken(TokenQuery);
        if (shell == IntPtr.Zero) return false;
        try { return IsElevated(shell); }
        finally { CloseHandle(shell); }
    }

    /// <summary>Token explorer.exe (shell desktop) bila milik akun yang sama dengan proses ini.</summary>
    private static IntPtr OpenShellToken(uint access)
    {
        var window = GetShellWindow();
        if (window == IntPtr.Zero || GetWindowThreadProcessId(window, out var pid) == 0 || pid == 0) return IntPtr.Zero;
        var token = OpenProcessTokenOf(pid, access | TokenQuery);
        if (token == IntPtr.Zero) return IntPtr.Zero;
        if (TokenUser(token) is { } owner && owner == WindowsIdentity.GetCurrent().User) return token;
        CloseHandle(token);
        return IntPtr.Zero;
    }

    private static IntPtr OpenProcessTokenOf(int pid, uint access)
    {
        var process = OpenProcess(ProcessQueryLimitedInformation, false, pid);
        if (process == IntPtr.Zero) return IntPtr.Zero;
        try { return OpenProcessToken(process, access, out var token) ? token : IntPtr.Zero; }
        finally { CloseHandle(process); }
    }

    private static SecurityIdentifier? TokenUser(IntPtr token)
    {
        GetTokenInformation(token, TokenUserClass, IntPtr.Zero, 0, out var length);
        if (length <= 0) return null;
        var buffer = Marshal.AllocHGlobal(length);
        try
        {
            if (!GetTokenInformation(token, TokenUserClass, buffer, length, out _)) return null;
            return new SecurityIdentifier(Marshal.ReadIntPtr(buffer)); // TOKEN_USER.User.Sid
        }
        catch { return null; }
        finally { Marshal.FreeHGlobal(buffer); }
    }

    private static bool IsElevated(IntPtr token)
    {
        var buffer = Marshal.AllocHGlobal(sizeof(int));
        try
        {
            // Gagal membaca dianggap elevated: proses itu tidak disentuh.
            return !GetTokenInformation(token, TokenElevationClass, buffer, sizeof(int), out _) || Marshal.ReadInt32(buffer) != 0;
        }
        finally { Marshal.FreeHGlobal(buffer); }
    }
}
