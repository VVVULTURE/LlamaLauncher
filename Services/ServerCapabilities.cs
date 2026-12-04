using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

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

    // Lazy, so a caller that arrives while a probe is running waits for that probe
    // instead of starting a second llama-server --help.
    private static readonly ConcurrentDictionary<string, Lazy<(ServerCapabilities Caps, string? Warning)>> Cache =
        new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Reads the capabilities from <c>llama-server --help</c> output.</summary>
    public static ServerCapabilities FromHelpText(string help)
    {
        var hasLoadMode = help.Contains("--load-mode", StringComparison.Ordinal);
        return new ServerCapabilities(hasLoadMode, hasLoadMode && help.Contains("mmap+mlock", StringComparison.Ordinal));
    }

    /// <summary>True when <paramref name="help"/> is recognisably llama-server's own help text.</summary>
    public static bool LooksLikeServerHelp(string help)
        => help.Contains("--model", StringComparison.Ordinal) && help.Contains("--port", StringComparison.Ordinal);

    /// <inheritdoc cref="Detect(string?, out string?)"/>
    public static ServerCapabilities Detect(string? serverExePath) => Detect(serverExePath, out _);

    /// <summary>
    /// Runs <c>llama-server --help</c> once per executable (re-checked when the file
    /// changes) and caches the answer. Falls back to <see cref="Legacy"/> if it can't run;
    /// <paramref name="warning"/> then says why, so a broken or wrong executable is
    /// reported instead of silently producing older flag forms.
    /// </summary>
    public static ServerCapabilities Detect(string? serverExePath, out string? warning)
    {
        warning = null;
        if (string.IsNullOrWhiteSpace(serverExePath))
        {
            warning = "The llama-server path is not set, so its version can't be checked. Assuming an older " +
                      "build (--no-mmap/--mlock flag forms).";
            return Legacy;
        }
        if (!File.Exists(serverExePath))
        {
            warning = $"llama-server was not found at {serverExePath}, so its version can't be checked. " +
                      "Assuming an older build (--no-mmap/--mlock flag forms).";
            return Legacy;
        }

        // Failures are cached too: the probe can take up to 15 s. Replacing the exe changes
        // the key and re-probes. Prewarm() runs it off the UI thread as soon as the path is
        // known, so the launcher, preview and INI writer normally find the answer cached.
        var (caps, cachedWarning) = Entry(serverExePath).Value;
        warning = cachedWarning;
        return caps;
    }

    /// <summary>
    /// Starts the <c>--help</c> probe for <paramref name="serverExePath"/> on a background
    /// thread, so a later <see cref="Detect(string?)"/> (often on the UI thread) doesn't wait for it.
    /// </summary>
    public static void Prewarm(string? serverExePath)
    {
        if (string.IsNullOrWhiteSpace(serverExePath) || !File.Exists(serverExePath)) return;
        _ = DetectAsync(serverExePath);
    }

    /// <summary><see cref="Detect(string?)"/> on a background thread.</summary>
    public static Task<ServerCapabilities> DetectAsync(string? serverExePath)
        => Task.Run(() => Detect(serverExePath));

    /// <summary>
    /// The capabilities if they are known without running anything: always true for a blank
    /// or missing path (<see cref="Legacy"/>), otherwise only once the probe has finished.
    /// </summary>
    public static bool TryGetCached(string? serverExePath, out ServerCapabilities caps)
    {
        caps = Legacy;
        if (string.IsNullOrWhiteSpace(serverExePath) || !File.Exists(serverExePath)) return true;
        if (Cache.TryGetValue(KeyFor(serverExePath), out var entry) && entry.IsValueCreated)
        {
            caps = entry.Value.Caps;
            return true;
        }
        return false;
    }

    private static string KeyFor(string serverExePath)
    {
        long ticks, length;
        try
        {
            // Size too: copying a build keeps its timestamp, so two builds can share one.
            var file = new FileInfo(serverExePath);
            ticks = file.LastWriteTimeUtc.Ticks;
            length = file.Exists ? file.Length : 0;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException
                                       or NotSupportedException)
        {
            ticks = 0; // the probe itself reports what is wrong with the file
            length = 0;
        }
        return serverExePath + "|" + ticks + "|" + length;
    }

    private static Lazy<(ServerCapabilities Caps, string? Warning)> Entry(string serverExePath)
        => Cache.GetOrAdd(KeyFor(serverExePath),
            _ => new Lazy<(ServerCapabilities Caps, string? Warning)>(
                () => Probe(serverExePath), LazyThreadSafetyMode.ExecutionAndPublication));

    private static (ServerCapabilities Caps, string? Warning) Probe(string serverExePath)
    {
        const string fallback = " Assuming an older build (--no-mmap/--mlock flag forms).";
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
            if (proc is null)
                return (Legacy, $"Could not run \"{serverExePath} --help\".{fallback}");

            // Read both streams concurrently so a full pipe can't stall the process.
            var stdout = proc.StandardOutput.ReadToEndAsync();
            var stderr = proc.StandardError.ReadToEndAsync();
            if (!proc.WaitForExit(15_000))
            {
                try { proc.Kill(entireProcessTree: true); } catch (InvalidOperationException) { }
                return (Legacy, $"\"{serverExePath} --help\" did not finish within 15 s.{fallback}");
            }

            var help = stdout.Result + "\n" + stderr.Result;
            if (!LooksLikeServerHelp(help))
            {
                return (Legacy,
                    $"\"{Path.GetFileName(serverExePath)} --help\" exited with code {proc.ExitCode} and did not print " +
                    $"llama-server's options; check the llama-server path (missing DLLs or the wrong program?).{fallback}");
            }

            return (FromHelpText(help), null);
        }
        // Any failure falls back to Legacy with a warning. The result is cached (in a Lazy),
        // so the probe must never throw: a cached exception would be rethrown on every call.
        catch (Exception ex)
        {
            return (Legacy, $"Could not run \"{serverExePath} --help\": {ex.Message}.{fallback}");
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

    /// <summary>
    /// Explains a "No mmap" + "Mlock" combination this build can't express, or null. Builds that
    /// have --load-mode but not "mmap+mlock" only offer "none" (no mmap, no lock) and "mlock"
    /// (mmap + lock); <see cref="LoadModeFor"/> picks "mlock", so the model stays memory-mapped.
    /// </summary>
    public string? LoadModeNote(bool noMmap, bool mlock)
        => HasLoadMode && !HasMmapPlusMlock && noMmap && mlock
            ? "this llama-server build can't combine \"No mmap\" with \"Mlock\"; using --load-mode mlock " +
              "(memory-mapped and locked). Update llama-server to load without mmap and lock."
            : null;
}
