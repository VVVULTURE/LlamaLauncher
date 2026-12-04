using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;
using LlamaLauncher.Models;
using LlamaLauncher.Services;
using Xunit;

namespace LlamaLauncher.Tests;

/// <summary>A scratch folder that is deleted afterwards.</summary>
public sealed class TempDir : IDisposable
{
    public string Path { get; } = System.IO.Path.Combine(System.IO.Path.GetTempPath(),
        "llt-" + Guid.NewGuid().ToString("N"));

    public TempDir() => Directory.CreateDirectory(Path);

    public string File(string name) => System.IO.Path.Combine(Path, name);

    public string Write(string name, string content)
    {
        var path = File(name);
        Directory.CreateDirectory(System.IO.Path.GetDirectoryName(path)!);
        System.IO.File.WriteAllText(path, content);
        return path;
    }

    public void Dispose()
    {
        try { Directory.Delete(Path, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }
}

public static class Json
{
    public static JsonObject Read(string path) => JsonNode.Parse(System.IO.File.ReadAllText(path))!.AsObject();

    public static string Str(JsonNode? node) => node?.GetValue<string>() ?? "<null>";
}

/// <summary>Catalog entries used by tests, independent of the shipped catalog.</summary>
public static class TestCatalog
{
    public static McpServerDefinition Local(string id, string signature, params string[] command) => new()
    {
        Id = id, DisplayName = id, Description = id, Requirement = "-",
        Transport = McpTransport.Local, Command = command, Signature = signature, TimeoutMs = 60000
    };

    public static McpServerDefinition Remote(string id, string url) => new()
    {
        Id = id, DisplayName = id, Description = id, Requirement = "-",
        Transport = McpTransport.Remote, Url = url, Signature = url
    };

    public static HashSet<string> Ids(params string[] ids) => new(ids, StringComparer.OrdinalIgnoreCase);
}

/// <summary>Stands in for the Kilo CLI so tests can simulate "Kilo rejects this config".</summary>
public sealed class FakeKiloCli(bool valid, string message, bool ran = true) : KiloCli("does-not-matter")
{
    public int Calls { get; private set; }
    public string? LastJson { get; private set; }

    public override CheckResult CheckConfig(string configJson)
    {
        Calls++;
        LastJson = configJson;
        return new CheckResult(ran, valid, message);
    }
}

/// <summary>A [Fact] that is reported as skipped unless the real Kilo CLI is installed.</summary>
public sealed class RealKiloFactAttribute : FactAttribute
{
    public RealKiloFactAttribute()
    {
        if (!new KiloCli().IsInstalled)
            Skip = "Kilo CLI not installed on this machine";
    }
}

/// <summary>
/// A [Fact] that needs the real Kilo CLI and node (for the fixture MCP server). Reported as
/// skipped, not passed, when either is missing, on every OS.
/// </summary>
public sealed class RealKiloWithNodeFactAttribute : FactAttribute
{
    public RealKiloWithNodeFactAttribute()
    {
        if (!new KiloCli().IsInstalled)
            Skip = "Kilo CLI not installed on this machine";
        else if (!CommandLocator.Exists("node"))
            Skip = "node not found on PATH (needed for the fixture MCP server)";
    }
}

/// <summary>A [Fact] that is reported as skipped unless a native Claude Code CLI is installed.</summary>
public sealed class RealClaudeFactAttribute : FactAttribute
{
    public RealClaudeFactAttribute()
    {
        if (!new ClaudeCli().IsInstalled)
            Skip = "Claude Code CLI not installed on this machine";
        else if (!CommandLocator.Exists("node"))
            Skip = "node not found on PATH (needed for the fixture MCP server)";
    }
}

/// <summary>A [Fact] that is reported as skipped unless the OpenCode executable is found.</summary>
public sealed class RealOpenCodeFactAttribute : FactAttribute
{
    public RealOpenCodeFactAttribute()
    {
        if (RealOpenCode.Find() is null)
            Skip = "OpenCode not installed on this machine";
        else if (!CommandLocator.Exists("node"))
            Skip = "node not found on PATH (needed for the fixture MCP server)";
    }
}

/// <summary>A [Fact] that only means something on Windows; reported as skipped elsewhere.</summary>
public sealed class WindowsFactAttribute : FactAttribute
{
    public WindowsFactAttribute()
    {
        if (!OperatingSystem.IsWindows())
            Skip = "Windows only";
    }
}

public static class RealOpenCode
{
    /// <summary>
    /// The native opencode executable: npm's Windows package (the opencode.cmd shim can't be
    /// started without a shell), or opencode on PATH elsewhere.
    /// </summary>
    public static string? Find()
    {
        var npm = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "npm",
                               "node_modules", "opencode-ai", "node_modules", "opencode-windows-x64", "bin", "opencode.exe");
        if (File.Exists(npm)) return npm;
        return OperatingSystem.IsWindows() ? null : CommandLocator.Find("opencode");
    }
}

/// <summary>Runs the real kilo executable against an isolated config directory.</summary>
public static class RealKilo
{
    public static (int Exit, string Output) Run(string cfgDir, string workDir, params string[] args)
    {
        var exe = new KiloCli().Executable ?? throw new InvalidOperationException("kilo not installed");
        var psi = new ProcessStartInfo(exe)
        {
            WorkingDirectory = workDir, RedirectStandardOutput = true, RedirectStandardError = true,
            RedirectStandardInput = true, UseShellExecute = false, CreateNoWindow = true,
            StandardOutputEncoding = System.Text.Encoding.UTF8, StandardErrorEncoding = System.Text.Encoding.UTF8
        };
        foreach (var a in args) psi.ArgumentList.Add(a);
        psi.Environment["NO_COLOR"] = "1";
        psi.Environment.Remove("FORCE_COLOR");
        psi.Environment["KILO_CONFIG_DIR"] = cfgDir;
        using var p = Process.Start(psi)!;
        p.StandardInput.Close();
        var o = p.StandardOutput.ReadToEndAsync();
        var e = p.StandardError.ReadToEndAsync();
        if (!p.WaitForExit(60_000)) { p.Kill(true); throw new TimeoutException("kilo timed out: " + string.Join(' ', args)); }
        var text = o.Result + "\n" + e.Result;
        return (p.ExitCode, System.Text.RegularExpressions.Regex.Replace(text, "\u001b\\[[0-9;]*[A-Za-z]", ""));
    }

    /// <summary>Like <see cref="Run"/> but with extra environment variables (for example a token).</summary>
    public static (int Exit, string Output) RunWithEnv(string cfgDir, string workDir,
        IReadOnlyDictionary<string, string> env, params string[] args)
    {
        var exe = new KiloCli().Executable ?? throw new InvalidOperationException("kilo not installed");
        var psi = new ProcessStartInfo(exe)
        {
            WorkingDirectory = workDir, RedirectStandardOutput = true, RedirectStandardError = true,
            RedirectStandardInput = true, UseShellExecute = false, CreateNoWindow = true,
            StandardOutputEncoding = System.Text.Encoding.UTF8, StandardErrorEncoding = System.Text.Encoding.UTF8
        };
        foreach (var a in args) psi.ArgumentList.Add(a);
        psi.Environment["NO_COLOR"] = "1";
        psi.Environment.Remove("FORCE_COLOR");
        psi.Environment["KILO_CONFIG_DIR"] = cfgDir;
        foreach (var kv in env) psi.Environment[kv.Key] = kv.Value;
        using var p = Process.Start(psi)!;
        p.StandardInput.Close();
        var o = p.StandardOutput.ReadToEndAsync();
        var e = p.StandardError.ReadToEndAsync();
        if (!p.WaitForExit(60_000)) { p.Kill(true); throw new TimeoutException("kilo timed out: " + string.Join(' ', args)); }
        var text = o.Result + "\n" + e.Result;
        return (p.ExitCode, System.Text.RegularExpressions.Regex.Replace(text, "\u001b\\[[0-9;]*[A-Za-z]", ""));
    }

    /// <summary>Parses the JSON object that follows the banner in `kilo debug agent` / `kilo models --verbose` output.</summary>
    public static JsonNode ParseJsonFrom(string output, int startAt = 0)
    {
        var start = output.IndexOf('{', startAt);
        Assert.True(start >= 0, "no JSON in output: " + output);
        var reader = new Utf8JsonReader(System.Text.Encoding.UTF8.GetBytes(output[start..]));
        return JsonNode.Parse(ref reader)!;
    }
}
