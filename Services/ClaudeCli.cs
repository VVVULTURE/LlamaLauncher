using System.Diagnostics;
using System.Text;
using System.Text.RegularExpressions;

namespace LlamaLauncher.Services;

/// <summary>
/// Thin wrapper around the installed Claude Code CLI, used only to manage one user-scope MCP server
/// through its own <c>claude mcp</c> commands. Claude Code keeps MCP servers in an internal file
/// (<c>.claude.json</c>) that is not a documented format, so the app never edits it directly.
/// </summary>
public partial class ClaudeCli
{
    /// <summary>What <c>claude mcp get &lt;name&gt;</c> reported.</summary>
    /// <param name="ReadOnly">The X-MCP-Readonly header's value, or empty when it is not set.</param>
    public sealed record McpEntry(bool Exists, string Scope, string Type, string Url, string Authorization,
                                  string ReadOnly = "");

    public readonly record struct Outcome(bool Ok, string Message);

    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(60);

    private readonly string? _explicitExe;
    private readonly IReadOnlyDictionary<string, string>? _environment;
    private string? _exe;
    private bool _located;

    /// <param name="explicitExe">Path to claude; null searches the machine.</param>
    /// <param name="environment">Extra environment variables for the child process (for example CLAUDE_CONFIG_DIR).</param>
    public ClaudeCli(string? explicitExe = null, IReadOnlyDictionary<string, string>? environment = null)
    {
        _explicitExe = explicitExe;
        _environment = environment;
    }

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

    /// <summary>
    /// A native executable only (<c>claude.exe</c> on Windows, <c>claude</c> elsewhere): the npm
    /// <c>claude.cmd</c> shim cannot be started without a shell, which would also mangle the JSON argument.
    /// </summary>
    internal static string? Locate()
    {
        var file = OperatingSystem.IsWindows() ? "claude.exe" : "claude";
        var dirs = (Environment.GetEnvironmentVariable("PATH") ?? string.Empty)
            .Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        foreach (var dir in dirs)
        {
            var candidate = Path.Combine(dir, file);
            if (File.Exists(candidate)) return candidate;
        }

        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (!string.IsNullOrEmpty(home))
        {
            var native = Path.Combine(home, ".local", "bin", file);
            if (File.Exists(native)) return native;
        }
        return null;
    }

    public virtual McpEntry GetMcp(string name)
    {
        var run = Run(["mcp", "get", name]);
        if (run is null) return new McpEntry(false, "", "", "", "");
        if (run.Value.ExitCode != 0) return new McpEntry(false, "", "", "", "");

        string Field(string label)
        {
            var m = Regex.Match(run.Value.Output, @"(?m)^\s*" + Regex.Escape(label) + @":\s*(.*?)\s*$");
            return m.Success ? m.Groups[1].Value : "";
        }
        return new McpEntry(true, Field("Scope"), Field("Type"), Field("URL"), Field("Authorization"),
                            Field(GitHubMcp.ReadOnlyHeader));
    }

    public virtual Outcome AddHttpMcp(string name, string url, IReadOnlyDictionary<string, string> headers)
    {
        var json = new System.Text.Json.Nodes.JsonObject
        {
            ["type"] = "http",
            ["url"] = url,
            ["headers"] = new System.Text.Json.Nodes.JsonObject(
                headers.Select(h => new KeyValuePair<string, System.Text.Json.Nodes.JsonNode?>(h.Key, h.Value)))
        }.ToJsonString();

        var run = Run(["mcp", "add-json", "--scope", "user", name, json]);
        if (run is null) return new Outcome(false, "Claude Code CLI could not be run.");
        return run.Value.ExitCode == 0
            ? new Outcome(true, "added to Claude Code (user scope)")
            : new Outcome(false, "Claude Code refused: " + Clean(run.Value.Output));
    }

    public virtual Outcome RemoveMcp(string name)
    {
        var run = Run(["mcp", "remove", name, "--scope", "user"]);
        if (run is null) return new Outcome(false, "Claude Code CLI could not be run.");
        return run.Value.ExitCode == 0
            ? new Outcome(true, "removed from Claude Code (user scope)")
            : new Outcome(false, "Claude Code refused: " + Clean(run.Value.Output));
    }

    private static string Clean(string output)
        => SecretMask.Mask(string.Join(" | ", AnsiEscape().Replace(output, "")
            .Replace("\r", "").Split('\n').Select(l => l.Trim()).Where(l => l.Length > 0)));

    [GeneratedRegex(@"\u001b\[[0-9;]*[A-Za-z]")]
    private static partial Regex AnsiEscape();

    private (int ExitCode, string Output)? Run(IEnumerable<string> args)
    {
        var exe = Executable;
        if (exe is null) return null;
        try
        {
            var psi = new ProcessStartInfo(exe)
            {
                WorkingDirectory = Path.GetTempPath(),
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                RedirectStandardInput = true,
                UseShellExecute = false,
                CreateNoWindow = true,
                StandardOutputEncoding = Encoding.UTF8,
                StandardErrorEncoding = Encoding.UTF8
            };
            // ArgumentList quotes each argument itself, so the JSON reaches Claude Code intact.
            foreach (var a in args) psi.ArgumentList.Add(a);
            psi.Environment["NO_COLOR"] = "1";
            psi.Environment.Remove("FORCE_COLOR");
            if (_environment is not null)
                foreach (var kv in _environment) psi.Environment[kv.Key] = kv.Value;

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
            Task.WaitAll([stdout, stderr], TimeSpan.FromSeconds(5));
            return (process.ExitCode, AnsiEscape().Replace(stdout.Result + "\n" + stderr.Result, ""));
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException
                                       or IOException or AggregateException)
        {
            return null;
        }
    }
}
