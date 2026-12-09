using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace ZidWindowsApps;

/// <summary>
/// Pagar pengaman untuk operasi hapus. Menolak folder "wadah" (drive root, Program Files, Users, AppData, dst.)
/// dan apa pun yang berada di dalam folder Windows.
/// </summary>
public static class PathGuard
{
    private static readonly StringComparison Cmp = StringComparison.OrdinalIgnoreCase;

    public static string Normalize(string path)
    {
        try
        {
            var full = Path.GetFullPath(Environment.ExpandEnvironmentVariables(path.Trim().Trim('"')));
            var root = Path.GetPathRoot(full) ?? "";
            return full.Length > root.Length ? full.TrimEnd('\\', '/') : full;
        }
        catch
        {
            return path.Trim();
        }
    }

    private static IEnumerable<string> ContainerFolders()
    {
        var list = new List<string?>
        {
            Environment.GetFolderPath(Environment.SpecialFolder.Windows),
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86),
            Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            Environment.GetFolderPath(Environment.SpecialFolder.Desktop),
            Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments),
            Environment.GetFolderPath(Environment.SpecialFolder.CommonProgramFiles),
            Environment.GetFolderPath(Environment.SpecialFolder.CommonProgramFilesX86),
        };
        var profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (!string.IsNullOrEmpty(profile))
        {
            list.Add(Path.GetDirectoryName(profile)); // C:\Users
            list.Add(Path.Combine(profile, "Downloads"));
            list.Add(Path.Combine(profile, "AppData"));
        }
        return list.Where(p => !string.IsNullOrWhiteSpace(p)).Select(p => Normalize(p!)).Distinct(StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Folder milik Windows sendiri. Folder ini dan seluruh isinya tidak pernah boleh diusulkan atau dihapus
    /// (mis. Common Files\System berisi ADO/OLE DB yang dipakai Windows dan banyak aplikasi).
    /// </summary>
    private static IEnumerable<string> SystemFolders()
    {
        static string F(Environment.SpecialFolder f) => Environment.GetFolderPath(f);
        var programRoots = new[] { F(Environment.SpecialFolder.ProgramFiles), F(Environment.SpecialFolder.ProgramFilesX86) };
        var programNames = new[]
        {
            "Windows Defender", "Windows Defender Advanced Threat Protection", "Windows Mail", "Windows Media Player", "Windows Multimedia Platform",
            "Windows NT", "Windows Photo Viewer", "Windows Portable Devices", "Windows Security", "Windows Sidebar", "WindowsApps",
            "WindowsPowerShell", "ModifiableWindowsApps", "Microsoft.NET", "dotnet", "Internet Explorer", "Reference Assemblies", "MSBuild",
            "Uninstall Information", "Microsoft Update Health Tools",
        };
        var commonNames = new[] { "System", "Microsoft Shared", "Services", "SpeechEngines", "Designer" };
        var list = new List<string>();
        foreach (var root in programRoots.Where(r => !string.IsNullOrEmpty(r)))
        {
            list.AddRange(programNames.Select(n => Path.Combine(root, n)));
            list.AddRange(commonNames.Select(n => Path.Combine(root, "Common Files", n)));
        }
        var data = F(Environment.SpecialFolder.CommonApplicationData);
        if (!string.IsNullOrEmpty(data))
            list.AddRange(new[] { "Microsoft", "Package Cache", "Packages", "regid.1991-06.com.microsoft", "USOPrivate", "USOShared", "ssh", "WindowsHolographicDevices" }.Select(n => Path.Combine(data, n)));
        var local = F(Environment.SpecialFolder.LocalApplicationData);
        if (!string.IsNullOrEmpty(local))
            list.AddRange(new[] { "Microsoft", "Packages", "ConnectedDevicesPlatform", "D3DSCache", "Comms", "PeerDistRepub", "Publishers" }.Select(n => Path.Combine(local, n)));
        var roaming = F(Environment.SpecialFolder.ApplicationData);
        if (!string.IsNullOrEmpty(roaming)) list.Add(Path.Combine(roaming, "Microsoft"));
        var profile = F(Environment.SpecialFolder.UserProfile);
        if (!string.IsNullOrEmpty(profile)) list.Add(Path.Combine(profile, "AppData", "LocalLow", "Microsoft"));
        return list.Select(Normalize).Distinct(StringComparer.OrdinalIgnoreCase);
    }

    // Grup Start Menu bawaan Windows; shortcut aplikasi lain di Start Menu tetap boleh dibersihkan.
    private static readonly HashSet<string> StartMenuSystemGroups = new(StringComparer.OrdinalIgnoreCase)
    {
        "Accessibility", "Accessories", "Administrative Tools", "System Tools", "Maintenance", "Windows PowerShell", "Windows Tools",
        "Windows Accessories", "Windows Administrative Tools", "Windows Ease of Access", "Windows System",
    };

    /// <summary>Lokasi di dalam folder Microsoft yang berisi shortcut aplikasi (Start Menu, Taskbar pinned).</summary>
    private static IEnumerable<string> ShortcutAreas()
    {
        static string F(Environment.SpecialFolder f) => Environment.GetFolderPath(f);
        return new[]
        {
            F(Environment.SpecialFolder.Programs), F(Environment.SpecialFolder.CommonPrograms),
            Path.Combine(F(Environment.SpecialFolder.ApplicationData), "Microsoft", "Internet Explorer", "Quick Launch", "User Pinned", "TaskBar"),
        }.Where(p => p.Length > 0 && Path.IsPathRooted(p)).Select(Normalize);
    }

    /// <summary>True bila path adalah atau berada di dalam folder milik Windows (lihat <see cref="SystemFolders"/>).</summary>
    public static bool IsSystemOwned(string path)
    {
        var p = Normalize(path);
        foreach (var area in ShortcutAreas())
        {
            if (!p.StartsWith(area + "\\", Cmp)) continue;
            var first = p[(area.Length + 1)..].Split('\\')[0];
            // Folder Startup sendiri milik Windows; shortcut di dalamnya boleh dibersihkan.
            if (first.Equals("Startup", Cmp)) return p.Length == area.Length + 1 + first.Length;
            return StartMenuSystemGroups.Contains(first);
        }
        return SystemFolders().Any(s => IsUnder(p, s));
    }

    public static bool IsUnder(string path, string parent)
    {
        var p = Normalize(path);
        var d = Normalize(parent);
        if (p.Equals(d, Cmp)) return true;
        return p.StartsWith(d.TrimEnd('\\') + "\\", Cmp);
    }

    /// <summary>True bila path tidak boleh dihapus sebagai "leftover" / target pembersihan.</summary>
    public static bool IsProtected(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) return true;
        var p = Normalize(path);
        var root = Path.GetPathRoot(p);
        if (!string.IsNullOrEmpty(root) && (p.Equals(root.TrimEnd('\\'), Cmp) || p.Equals(root, Cmp))) return true;

        var windows = Normalize(Environment.GetFolderPath(Environment.SpecialFolder.Windows));
        if (IsUnder(p, windows) || IsSystemOwned(p)) return true;
        var temp = Normalize(Path.GetTempPath());
        if (p.Equals(temp, Cmp)) return true;

        foreach (var container in ContainerFolders())
        {
            // sama persis, atau p adalah induk dari folder wadah (mis. C:\Program Files\..)
            if (p.Equals(container, Cmp)) return true;
            if (container.StartsWith(p + "\\", Cmp)) return true;
        }
        return false;
    }

    /// <summary>Cocok dengan daftar pengecualian pengguna, dengan batas folder yang benar.</summary>
    public static bool IsExcluded(string path, IEnumerable<string> excluded)
    {
        foreach (var e in excluded)
        {
            if (string.IsNullOrWhiteSpace(e)) continue;
            if (IsUnder(path, e)) return true;
        }
        return false;
    }
}
