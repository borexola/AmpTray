using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using AmpTray.Logging;
using Microsoft.Win32;

namespace AmpTray.Platform;

/// <summary>
/// Where RivaTuner Statistics Server (RTSS) is installed, and starting it. AmpTray does not ship RTSS;
/// it only finds a copy the user installed (on its own or with MSI Afterburner).
/// </summary>
public static class RtssInstall
{
    public const string ExeName = "RTSS.exe";
    public const string DownloadUrl = "https://www.guru3d.com/download/rtss-rivatuner-statistics-server-download/";
    private const string DisplayNameStart = "RivaTuner Statistics Server";
    private const string UninstallKey = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall";
    private const string OwnKey = @"SOFTWARE\Unwinder\RTSS";

    /// <summary>Full path of RTSS.exe, or null when no installed copy was found. <paramref name="source"/> says where it was found.</summary>
    public static string? Find(out string source)
    {
        foreach (var (folder, from) in Candidates())
        {
            string? exe = ExeIn(folder);
            if (exe == null) continue;
            source = from;
            return exe;
        }
        source = "";
        return null;
    }

    public static string? Find() => Find(out _);

    /// <summary>The value as a path of RTSS.exe: a folder that holds it, or a file in that folder (the exe itself, its uninstaller or its icon).</summary>
    private static string? ExeIn(string? value)
    {
        try
        {
            string path = (value ?? "").Trim();
            // "C:\…\uninstall.exe" /S   or   C:\…\RTSS.exe,0
            if (path.StartsWith('"')) path = path.IndexOf('"', 1) is > 0 and var end ? path[1..end] : path.Trim('"');
            int comma = path.LastIndexOf(',');
            if (comma > 2 && int.TryParse(path[(comma + 1)..], out _)) path = path[..comma];
            path = Environment.ExpandEnvironmentVariables(path.Trim());
            if (path.Length == 0 || !Path.IsPathFullyQualified(path)) return null;
            string folder = Path.HasExtension(path) && !Directory.Exists(path) ? Path.GetDirectoryName(path) ?? "" : path;
            if (folder.Length == 0) return null;
            string exe = Path.Combine(folder, ExeName);
            return File.Exists(exe) ? exe : null;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>Folders (or files in them) the registry names for RTSS, most direct first, then the usual folder.</summary>
    private static IEnumerable<(string Value, string Source)> Candidates()
    {
        var views = new[] { RegistryView.Registry32, RegistryView.Registry64 }; // RTSS is a 32-bit program: its keys are under WOW6432Node
        foreach (var view in views)
        {
            // RTSS's own key.
            foreach (string name in new[] { "InstallDir", "InstallPath" })
                if (Read(RegistryHive.LocalMachine, view, OwnKey, name) is { } own)
                    yield return (own, $@"HKLM\{OwnKey} {name} ({view})");
        }
        foreach (var hive in new[] { RegistryHive.LocalMachine, RegistryHive.CurrentUser })
        {
            foreach (var view in views)
            {
                foreach (var (key, values) in Uninstalls(hive, view))
                    foreach (var (name, value) in values)
                        yield return (value, $@"{hive}\{UninstallKey}\{key} {name} ({view})");
            }
        }
        foreach (var special in new[] { Environment.SpecialFolder.ProgramFilesX86, Environment.SpecialFolder.ProgramFiles })
        {
            string root = Environment.GetFolderPath(special);
            if (root.Length > 0) yield return (Path.Combine(root, DisplayNameStart), "the usual folder");
        }
    }

    private static string? Read(RegistryHive hive, RegistryView view, string path, string name)
    {
        try
        {
            using var root = RegistryKey.OpenBaseKey(hive, view);
            using var key = root.OpenSubKey(path);
            return key?.GetValue(name) as string;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>The uninstall entries whose DisplayName starts with "RivaTuner Statistics Server", with the values that can name its folder.</summary>
    private static List<(string Key, List<(string Name, string Value)> Values)> Uninstalls(RegistryHive hive, RegistryView view)
    {
        var found = new List<(string, List<(string, string)>)>();
        try
        {
            using var root = RegistryKey.OpenBaseKey(hive, view);
            using var uninstall = root.OpenSubKey(UninstallKey);
            if (uninstall == null) return found;
            foreach (string sub in uninstall.GetSubKeyNames())
            {
                try
                {
                    using var key = uninstall.OpenSubKey(sub);
                    if (key?.GetValue("DisplayName") is not string display || !display.StartsWith(DisplayNameStart, StringComparison.OrdinalIgnoreCase)) continue;
                    var values = new List<(string, string)>();
                    foreach (string name in new[] { "InstallLocation", "DisplayIcon", "UninstallString" })
                        if (key.GetValue(name) is string v && v.Trim().Length > 0) values.Add((name, v));
                    found.Add((sub, values));
                }
                catch
                {
                    // An entry we may not read: the next one.
                }
            }
        }
        catch
        {
            // No such hive or view.
        }
        return found;
    }

    /// <summary>Starts the installed RTSS. It asks for administrator approval itself (Windows shows the prompt). False when it could not be started.</summary>
    public static bool Start()
    {
        string? exe = Find(out string source);
        if (exe == null) return false;
        try
        {
            using var p = Process.Start(new ProcessStartInfo(exe) { UseShellExecute = true, WorkingDirectory = Path.GetDirectoryName(exe) ?? "" });
            AppLog.Info("overlay", "start-rtss", "RivaTuner Statistics Server started on request", ("found", source));
            return true;
        }
        catch (Exception ex)
        {
            // Approval declined, or the file went away.
            AppLog.Warn("overlay", "start-rtss-failed", "RivaTuner Statistics Server could not be started: " + ex.Message, ("found", source));
            return false;
        }
    }
}
