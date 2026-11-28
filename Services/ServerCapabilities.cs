using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;

namespace LlamaLauncher.Services;

/// <summary>
/// Which model-loading flags a llama-server build understands. llama.cpp replaced
/// --no-mmap / --mlock with --load-mode (PR #20834, July 2026), kept the old flags as
/// deprecated aliases, then removed them (PR #28334, September 2026). Later builds also
/// added the "mmap+mlock" value. Profiles keep their two checkboxes, and the launcher
/// translates them for whichever build is selected.
/// </summary>
/// <param name="HasLoadMode">The build accepts --load-mode.</param>
/// <param name="HasMmapPlusMlock">The build offers the "mmap+mlock" value, where plain
/// "mlock" means "load into RAM without mmap, and lock".</param>
public sealed record ServerCapabilities(bool HasLoadMode, bool HasMmapPlusMlock)
{
    /// <summary>A build from before --load-mode (or one that couldn't be checked).</summary>
    public static readonly ServerCapabilities Legacy = new(false, false);

    private static readonly ConcurrentDictionary<string, ServerCapabilities> Cache = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Reads the capabilities from <c>llama-server --help</c> output.</summary>
    public static ServerCapabilities FromHelpText(string help)
    {
        var hasLoadMode = help.Contains("--load-mode", StringComparison.Ordinal);
        return new ServerCapabilities(hasLoadMode, hasLoadMode && help.Contains("mmap+mlock", StringComparison.Ordinal));
    }

    /// <summary>
    /// Runs <c>llama-server --help</c> once per executable (re-checked when the file
    /// changes) and caches the answer. Falls back to <see cref="Legacy"/> if it can't run.
    /// </summary>
    public static ServerCapabilities Detect(string? serverExePath)
    {
        if (string.IsNullOrWhiteSpace(serverExePath) || !File.Exists(serverExePath))
            return Legacy;

        var key = serverExePath + "|" + File.GetLastWriteTimeUtc(serverExePath).Ticks;
        return Cache.GetOrAdd(key, _ => Probe(serverExePath));
    }

    private static ServerCapabilities Probe(string serverExePath)
    {
        try
        {
            var psi = new ProcessStartInfo(serverExePath)
            {
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true,
                WorkingDirectory = Path.GetDirectoryName(serverExePath) ?? string.Empty
            };
            psi.ArgumentList.Add("--help");

            using var proc = Process.Start(psi);
            if (proc is null) return Legacy;

            // Read both streams concurrently so a full pipe can't stall the process.
            var stdout = proc.StandardOutput.ReadToEndAsync();
            var stderr = proc.StandardError.ReadToEndAsync();
            if (!proc.WaitForExit(15_000))
            {
                try { proc.Kill(entireProcessTree: true); } catch (InvalidOperationException) { }
                return Legacy;
            }
            return FromHelpText(stdout.Result + "\n" + stderr.Result);
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or IOException or InvalidOperationException)
        {
            return Legacy;
        }
    }

    /// <summary>
    /// The --load-mode value for a profile's "No mmap" / "Mlock" checkboxes, or null to
    /// pass nothing (the build's default, memory-mapped loading).
    /// </summary>
    public string? LoadModeFor(bool noMmap, bool mlock)
    {
        if (!noMmap && !mlock) return null;
        if (!mlock) return "none";              // read the whole model into RAM, no mmap
        if (HasMmapPlusMlock)
            return noMmap ? "mlock" : "mmap+mlock";
        return "mlock";                         // older --load-mode builds: mlock is mmap + lock
    }
}
