using System.Diagnostics;
using System.IO;
using System.Text;

namespace LlamaLauncher.Services;

/// <summary>
/// Thin wrapper around the installed Kilo CLI (<c>@kilocode/cli</c>). Used only for two
/// read-only things: reporting the installed version, and asking Kilo itself whether a
/// config is valid (<c>kilo config check</c>) before LlamaLauncher writes it.
/// <para>
/// The check runs against a throw-away copy of the candidate config in a temporary
/// directory (via <c>KILO_CONFIG_DIR</c>), never against the user's real files. Output of
/// <c>kilo debug config</c> is deliberately never used: Kilo prints resolved secrets there.
/// </para>
/// </summary>
public class KiloCli
{
    /// <summary>Outcome of <see cref="CheckConfig"/>.</summary>
    /// <param name="Ran">False when the CLI could not be run, so nothing was validated.</param>
    /// <param name="Valid">Meaningful only when <paramref name="Ran"/> is true.</param>
    /// <param name="Message">Kilo's own explanation, with temp paths and secrets removed.</param>
    public readonly record struct CheckResult(bool Ran, bool Valid, string Message);

    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(30);

    private readonly string? _explicitExe;
    private string? _exe;
    private bool _located;
    private string? _version;

    /// <param name="explicitExe">Path to the kilo executable; null searches the machine.</param>
    public KiloCli(string? explicitExe = null) => _explicitExe = explicitExe;

    /// <summary>Full path of the executable that will be run, or null when Kilo isn't installed.</summary>
    public string? Executable
    {
        get
        {
            if (!_located)
            {
                _exe = _explicitExe is { Length: > 0 } e ? (File.Exists(e) ? e : null) : Locate();
                _located = true;
            }
            return _exe;
        }
    }

    public bool IsInstalled => Executable is not null;

    /// <summary>The installed version (for example "7.8.40"), or null when unknown.</summary>
    public string? Version => _version ??= ReadVersion();

    // ---- Locating ------------------------------------------------------------

    /// <summary>
    /// Finds the real executable. Searched in order: <c>kilo</c> on PATH (including the user and
    /// machine PATH on Windows, so an install made after LlamaLauncher started is found), the
    /// standalone installer's <c>~/.kilo/bin</c>, then the native binary inside an npm global install.
    /// The npm shim (<c>kilo.cmd</c>) needs <c>node</c> on PATH, which a desktop app may not inherit,
    /// so on Windows the native <c>kilo.exe</c> the npm package ships is used instead of the shim.
    /// </summary>
    internal static string? Locate()
    {
        var dirs = CommandLocator.SearchDirectories();
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var standalone = string.IsNullOrEmpty(home) ? null : Path.Combine(home, ".kilo", "bin");

        if (!OperatingSystem.IsWindows())
        {
            foreach (var dir in dirs.Append(standalone ?? string.Empty).Where(d => d.Length > 0))
            {
                var candidate = Path.Combine(dir, "kilo");
                if (File.Exists(candidate)) return candidate;
            }
            return null;
        }

        // 1) A real kilo.exe on PATH, or from the standalone installer.
        foreach (var dir in dirs.Append(standalone ?? string.Empty).Where(d => d.Length > 0))
        {
            var exe = Path.Combine(dir, "kilo.exe");
            if (File.Exists(exe)) return exe;
        }

        // 2) The npm global install: <npm dir>\kilo.cmd next to node_modules\@kilocode\cli\...
        var npmDirs = dirs.Where(d => File.Exists(Path.Combine(d, "kilo.cmd")) || File.Exists(Path.Combine(d, "kilo.ps1")))
            .ToList();
        var appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        if (!string.IsNullOrEmpty(appData))
            npmDirs.Add(Path.Combine(appData, "npm"));

        foreach (var npm in npmDirs)
        {
            var modules = Path.Combine(npm, "node_modules");
            // The platform package is normally nested inside @kilocode/cli, but npm can hoist it.
            var scopes = new[]
            {
                Path.Combine(modules, "@kilocode", "cli", "node_modules", "@kilocode"),
                Path.Combine(modules, "@kilocode")
            };
            foreach (var scope in scopes)
            foreach (var pkg in new[] { "cli-windows-x64", "cli-windows-arm64", "cli-windows-x64-baseline" })
            {
                var exe = Path.Combine(scope, pkg, "bin", "kilo.exe");
                if (File.Exists(exe)) return exe;
            }
        }
        return null;
    }

    private string? ReadVersion()
    {
        var run = Run(["--version"], workDir: Path.GetTempPath(), configDir: null);
        if (run is null || run.Value.ExitCode != 0) return null;

        // The version is the last non-empty line that looks like one (logs may precede it).
        var lines = run.Value.Output.Split('\n');
        for (var i = lines.Length - 1; i >= 0; i--)
        {
            var t = lines[i].Trim();
            if (t.Length > 0 && char.IsDigit(t[0]) && t.Contains('.') && !t.Contains(' '))
                return t;
        }
        return null;
    }

    // ---- Validation ----------------------------------------------------------

    /// <summary>
    /// Asks Kilo to validate <paramref name="configJson"/> as a <c>kilo.json</c>. Catches unknown
    /// keys, wrong types, and malformed JSON. It does not check that a <c>model</c> reference
    /// names a real model, and it only warns (does not fail) about invalid single models.
    /// </summary>
    public virtual CheckResult CheckConfig(string configJson)
    {
        if (Executable is null)
            return new CheckResult(false, false, "Kilo CLI not found; config was not validated by Kilo.");

        RemoveStaleCheckFolders();
        var tmp = Path.Combine(Path.GetTempPath(), CheckFolderPrefix + Guid.NewGuid().ToString("N"));
        try
        {
            var cfgDir = Path.Combine(tmp, "cfg");
            var projDir = Path.Combine(tmp, "proj");
            // The candidate config can hold API keys. On Linux and macOS the temp folder is shared
            // by every account, so the check folder is made readable by this user only.
            CreatePrivateDirectory(tmp);
            Directory.CreateDirectory(cfgDir);
            Directory.CreateDirectory(projDir);
            File.WriteAllText(Path.Combine(cfgDir, "kilo.json"), configJson, new UTF8Encoding(false));

            var run = Run(["config", "check"], workDir: projDir, configDir: cfgDir);
            if (run is null)
                return new CheckResult(false, false, "Kilo CLI could not be run; config was not validated by Kilo.");

            var message = Sanitize(run.Value.Output, tmp);
            // exit 0 = clean; 1 = invalid, or a model Kilo had to skip (verified against 7.8.40).
            return new CheckResult(true, run.Value.ExitCode == 0, message);
        }
        finally
        {
            try { Directory.Delete(tmp, recursive: true); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // A stray temp folder is harmless.
            }
        }
    }

    private const string CheckFolderPrefix = "llamalauncher-kilo-check-";

    /// <summary>Creates <paramref name="path"/>; on Linux and macOS with owner-only access (700).</summary>
    private static void CreatePrivateDirectory(string path)
    {
        if (OperatingSystem.IsWindows())
            Directory.CreateDirectory(path); // %TEMP% is already private to the user
        else
            Directory.CreateDirectory(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
    }

    /// <summary>
    /// Deletes check folders left behind when the app was killed (or the machine lost power)
    /// during a check, so a copy of a config with its keys doesn't linger in the temp folder.
    /// Only folders older than a few minutes, so a check running in another copy of the app is left alone.
    /// </summary>
    private static void RemoveStaleCheckFolders()
    {
        try
        {
            var cutoff = DateTime.UtcNow - TimeSpan.FromMinutes(10);
            foreach (var dir in Directory.EnumerateDirectories(Path.GetTempPath(), CheckFolderPrefix + "*"))
            {
                try
                {
                    if (Directory.GetLastWriteTimeUtc(dir) < cutoff)
                        Directory.Delete(dir, recursive: true);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    // Another user's folder, or in use: leave it.
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            // The temp folder can't be listed; nothing to clean.
        }
    }

    /// <summary>
    /// Drops the banner, replaces the temp path with "kilo.json", and masks anything that looks
    /// like a credential, so the text is safe to show in the UI and the log.
    /// </summary>
    internal static string Sanitize(string output, string tempRoot)
    {
        var lines = new List<string>();
        output = System.Text.RegularExpressions.Regex.Replace(output, "\u001b\\[[0-9;]*[A-Za-z]", string.Empty);
        foreach (var raw in output.Replace("\r", string.Empty).Split('\n'))
        {
            var line = raw.TrimEnd();
            if (line.Trim().Length == 0) continue;
            if (line.Contains('█') || line.Contains("~~") || line.StartsWith("INFO ", StringComparison.Ordinal)) continue;

            line = line.Replace(tempRoot + Path.DirectorySeparatorChar + "cfg" + Path.DirectorySeparatorChar + "kilo.json",
                                "kilo.json", StringComparison.OrdinalIgnoreCase);
            line = line.Replace(tempRoot, "<temp>", StringComparison.OrdinalIgnoreCase);
            line = SecretMask.Mask(line);
            // The bare path header line adds nothing once the path is replaced.
            if (line.Trim() == "kilo.json") continue;
            lines.Add(line.Trim());
        }
        return string.Join(" | ", lines);
    }

    // ---- Process -------------------------------------------------------------

    private (int ExitCode, string Output)? Run(IEnumerable<string> args, string workDir, string? configDir)
    {
        var exe = Executable;
        if (exe is null) return null;

        try
        {
            var psi = new ProcessStartInfo(exe)
            {
                WorkingDirectory = workDir,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                RedirectStandardInput = true,
                UseShellExecute = false,
                CreateNoWindow = true,
                StandardOutputEncoding = Encoding.UTF8,
                StandardErrorEncoding = Encoding.UTF8
            };
            foreach (var a in args) psi.ArgumentList.Add(a);
            psi.Environment["NO_COLOR"] = "1";
            psi.Environment.Remove("FORCE_COLOR"); // would override NO_COLOR and put escape codes in the output
            if (configDir is not null) psi.Environment["KILO_CONFIG_DIR"] = configDir;

            using var process = Process.Start(psi);
            if (process is null) return null;
            process.StandardInput.Close();

            var stdout = process.StandardOutput.ReadToEndAsync();
            var stderr = process.StandardError.ReadToEndAsync();
            if (!process.WaitForExit(Timeout))
            {
                try { process.Kill(entireProcessTree: true); } catch (InvalidOperationException) { }
                return null;
            }
            // Ensure the readers drained.
            Task.WaitAll([stdout, stderr], TimeSpan.FromSeconds(5));
            return (process.ExitCode, stdout.Result + "\n" + stderr.Result);
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException
                                       or IOException or AggregateException)
        {
            return null;
        }
    }
}
