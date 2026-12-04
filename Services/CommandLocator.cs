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
            parts.Add(ReadRegistryPath(EnvironmentVariableTarget.User));
            parts.Add(ReadRegistryPath(EnvironmentVariableTarget.Machine));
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

    /// <summary>
    /// PATH entries with a stray double quote, such as <c>C:\Program Files\dotnet"</c>. Windows'
    /// <c>cmd.exe</c> reads a quote in PATH as the start of a quoted section that runs to the next
    /// quote, so every entry in between is merged into one folder name that does not exist. Tools
    /// started through <c>cmd</c> (the <c>npx.cmd</c> shim, and the coding agents that launch MCP
    /// servers with it) then cannot find <c>node</c> or <c>npx</c>, although <c>where npx</c> and
    /// <see cref="Find"/> (which drop the quotes) still can. An entry wrapped in quotes at both ends
    /// (<c>"C:\a;b"</c>) is valid and is not reported. Each problem is "Machine PATH: entry" or
    /// "User PATH: entry". Windows only; empty elsewhere.
    /// </summary>
    public static IReadOnlyList<string> PathQuoteProblems()
    {
        if (!OperatingSystem.IsWindows()) return [];
        var problems = new List<string>();
        problems.AddRange(StrayQuoteEntries(ReadRegistryPath(EnvironmentVariableTarget.Machine)).Select(e => "Machine PATH: " + e));
        problems.AddRange(StrayQuoteEntries(ReadRegistryPath(EnvironmentVariableTarget.User)).Select(e => "User PATH: " + e));
        return problems;
    }

    /// <summary>Test hook: replaces the registry read of the user and machine PATH.</summary>
    internal static Func<EnvironmentVariableTarget, string?>? RegistryPathOverride;

    private static string? ReadRegistryPath(EnvironmentVariableTarget target)
        => RegistryPathOverride is { } read ? read(target) : Environment.GetEnvironmentVariable("PATH", target);

    /// <summary>
    /// Entries of one PATH value that hold a quote that is not a matching pair around the whole
    /// entry. Split on ';' as <c>where</c> does, so the entry reported is the one the user sees in
    /// the Environment Variables dialog.
    /// </summary>
    internal static IReadOnlyList<string> StrayQuoteEntries(string? path)
    {
        if (string.IsNullOrEmpty(path) || !path.Contains('"')) return [];
        var result = new List<string>();
        foreach (var raw in path.Split(';', StringSplitOptions.RemoveEmptyEntries))
        {
            var entry = raw.Trim();
            var quotes = entry.Count(c => c == '"');
            if (quotes == 0) continue;
            var wrapped = quotes == 2 && entry.Length >= 2 && entry[0] == '"' && entry[^1] == '"';
            if (!wrapped) result.Add(entry);
        }
        return result;
    }

    /// <summary>
    /// A warning naming the PATH entries with a stray quote, or empty when there are none. Shared by
    /// the OpenCode, Kilo and Claude Code results because the problem breaks all three the same way.
    /// </summary>
    public static string PathQuoteWarning()
    {
        var problems = PathQuoteProblems();
        if (problems.Count == 0) return string.Empty;
        return "WARNING: your PATH has an entry with a stray double quote (" + string.Join("; ", problems) +
               "). Windows then cannot find node and npx for MCP servers started with npx (they show as failed with " +
               "\"Connection closed\"). Remove the quote in System Properties > Environment Variables, then restart " +
               "the terminal and the coding agent";
    }

    /// <summary>True when the variable has a value in this process or (Windows) the user's environment.</summary>
    public static bool EnvironmentVariableSet(string name)
    {
        if (!string.IsNullOrEmpty(Environment.GetEnvironmentVariable(name))) return true;
        return OperatingSystem.IsWindows()
               && !string.IsNullOrEmpty(Environment.GetEnvironmentVariable(name, EnvironmentVariableTarget.User));
    }
}
