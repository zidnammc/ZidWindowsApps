using System;
using System.IO;

namespace ZidWindowsApps;

public static class CommandLine
{
    /// <summary>
    /// Path exe dari sebuah baris perintah (ImagePath service, value Run, action task) tanpa menyentuh disk.
    /// Mengembalikan "" bila tidak ada path absolut yang bisa dibaca.
    /// </summary>
    public static string Executable(string? command)
    {
        if (string.IsNullOrWhiteSpace(command)) return "";
        var text = Environment.ExpandEnvironmentVariables(command.Trim());
        if (text.StartsWith(@"\??\", StringComparison.Ordinal)) text = text[4..];
        if (text.StartsWith(@"\SystemRoot\", StringComparison.OrdinalIgnoreCase))
            text = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), text[12..]);

        string path;
        if (text.StartsWith('"'))
        {
            var end = text.IndexOf('"', 1);
            path = end > 0 ? text[1..end] : text.Trim('"');
        }
        else
        {
            var exe = text.IndexOf(".exe", StringComparison.OrdinalIgnoreCase);
            path = exe > 0 ? text[..(exe + 4)] : text.Split(' ')[0];
        }
        path = path.Trim();
        try { return Path.IsPathRooted(path) ? Path.GetFullPath(path) : ""; }
        catch { return ""; }
    }
}
