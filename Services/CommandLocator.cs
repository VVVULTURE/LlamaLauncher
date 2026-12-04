using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace LlamaLauncher.Services;

/// <summary>
/// Finds commands the way a freshly opened terminal would. A desktop app keeps the PATH it was
/// started with, so on Windows the user and machine PATH from the registry are searched too:
/// a tool installed (or a PATH entry added) after LlamaLauncher started is still found.
/// </summary>
internal static class CommandLocator
{
    /// <summary>Directories searched, in order, without duplicates.</summary>
    public static IReadOnlyList<string> SearchDirectories()
    {
        var parts = new List<string?> { Environment.GetEnvironmentVariable("PATH") };
        if (OperatingSystem.IsWindows())
        {
            parts.Add(Environment.GetEnvironmentVariable("PATH", EnvironmentVariableTarget.User));
            parts.Add(Environment.GetEnvironmentVariable("PATH", EnvironmentVariableTarget.Machine));
        }

        var seen = new HashSet<string>(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        var dirs = new List<string>();
        foreach (var part in parts)
        {
            if (string.IsNullOrWhiteSpace(part)) continue;
            foreach (var raw in part.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                var dir = ExpandHome(Environment.ExpandEnvironmentVariables(raw.Trim('"')));
                if (dir.Length > 0 && seen.Add(dir)) dirs.Add(dir);
            }
        }
        return dirs;
    }

    /// <summary>
    /// Full path of <paramref name="command"/>, or null. A command with a directory part is checked as
    /// given. On Windows a bare name also matches name.exe, name.cmd, name.bat and name.com (PATHEXT).
    /// </summary>
    public static string? Find(string command)
    {
        if (string.IsNullOrWhiteSpace(command)) return null;
        command = ExpandHome(command.Trim());

        if (command.IndexOfAny([Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar]) >= 0)
            return Candidates(command).FirstOrDefault(File.Exists);

        foreach (var dir in SearchDirectories())
        {
            string combined;
            try { combined = Path.Combine(dir, command); }
            catch (ArgumentException) { continue; }

            var hit = Candidates(combined).FirstOrDefault(File.Exists);
            if (hit is not null) return hit;
        }
        return null;
    }

    public static bool Exists(string command) => Find(command) is not null;

    /// <summary>"~" or "~/x" (also "~\x") is the home folder, as a shell would read it in an MCP command.</summary>
    internal static string ExpandHome(string path)
    {
        if (path.Length == 0 || path[0] != '~') return path;
        if (path.Length > 1 && path[1] != '/' && path[1] != '\\') return path; // ~user isn't expanded
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        return string.IsNullOrEmpty(home) ? path : home + path[1..];
    }

    private static IEnumerable<string> Candidates(string path)
    {
        if (!OperatingSystem.IsWindows())
        {
            yield return path;
            yield break;
        }

        if (Path.HasExtension(path)) yield return path;
        var pathext = Environment.GetEnvironmentVariable("PATHEXT");
        var extensions = string.IsNullOrWhiteSpace(pathext)
            ? [".COM", ".EXE", ".BAT", ".CMD"]
            : pathext.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        foreach (var ext in extensions)
            yield return path + ext.ToLowerInvariant();
    }

    /// <summary>True when the variable has a value in this process or (Windows) the user's environment.</summary>
    public static bool EnvironmentVariableSet(string name)
    {
        if (!string.IsNullOrEmpty(Environment.GetEnvironmentVariable(name))) return true;
        return OperatingSystem.IsWindows()
               && !string.IsNullOrEmpty(Environment.GetEnvironmentVariable(name, EnvironmentVariableTarget.User));
    }
}
