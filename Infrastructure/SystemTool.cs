using System;
using System.Diagnostics;
using System.IO;

namespace ZidWindowsApps;

/// <summary>Menjalankan tool bawaan Windows (reg, sc, schtasks, taskkill) dari System32 tanpa shell.</summary>
public static class SystemTool
{
    public static (int Code, string Output) Run(string tool, int timeoutMs, params string[] args)
    {
        try
        {
            // Path absolut: tidak terpengaruh PATH atau file bernama sama di folder kerja.
            var psi = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, tool))
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };
            foreach (var a in args) psi.ArgumentList.Add(a);
            using var p = Process.Start(psi) ?? throw new InvalidOperationException(tool + " tidak dapat dijalankan.");
            // Baca stdout & stderr bersamaan agar tidak deadlock.
            var stdout = p.StandardOutput.ReadToEndAsync();
            var stderr = p.StandardError.ReadToEndAsync();
            if (!p.WaitForExit(timeoutMs))
            {
                try { p.Kill(true); } catch { }
                return (-1, tool + " tidak merespons.");
            }
            var error = stderr.Result.Trim();
            return (p.ExitCode, error.Length > 0 ? error : stdout.Result.Trim());
        }
        catch (Exception ex) { return (-1, ex.Message); }
    }
}
