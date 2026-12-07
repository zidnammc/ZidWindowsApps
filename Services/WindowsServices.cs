using System;
using System.Collections.Generic;
using Microsoft.Win32;

namespace ZidWindowsApps;

/// <summary>Service Win32 (bukan driver) beserta exe yang dijalankannya.</summary>
public sealed record Win32Service(string Name, string DisplayName, string ImagePath, string Executable);

public static class WindowsServices
{
    public const string ServicesKey = @"SYSTEM\CurrentControlSet\Services";
    private const int OwnProcess = 0x10, ShareProcess = 0x20;

    public static List<Win32Service> GetWin32Services()
    {
        var list = new List<Win32Service>();
        try
        {
            using var baseKey = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
            using var root = baseKey.OpenSubKey(ServicesKey);
            if (root == null) return list;
            foreach (var name in root.GetSubKeyNames())
            {
                try
                {
                    using var key = root.OpenSubKey(name);
                    if (key == null || key.GetValue("Type") is not int type || (type & (OwnProcess | ShareProcess)) == 0) continue;
                    var image = key.GetValue("ImagePath", "", RegistryValueOptions.DoNotExpandEnvironmentNames) as string ?? "";
                    var exe = CommandLine.Executable(image);
                    if (exe.Length == 0) continue;
                    list.Add(new Win32Service(name, key.GetValue("DisplayName") as string ?? name, image, exe));
                }
                catch { /* satu key rusak tidak menggagalkan daftar */ }
            }
        }
        catch { }
        return list;
    }
}
