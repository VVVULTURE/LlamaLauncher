using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using LlamaLauncher.Services;
using Xunit;

namespace LlamaLauncher.Tests;

/// <summary>
/// Tests that run the real installed Kilo CLI against isolated config directories
/// (<c>KILO_CONFIG_DIR</c> = a temp folder), never the user's own config. They prove what unit tests
/// cannot: that Kilo accepts what LlamaLauncher writes and acts on it. Skipped when Kilo is absent.
/// </summary>
public class KiloRealCliTests
{
    private static readonly KiloCli Cli = new();

    private static (string Cfg, string Proj) Dirs(TempDir t)
    {
        var cfg = Path.Combine(t.Path, "cfg"); var proj = Path.Combine(t.Path, "proj");
        Directory.CreateDirectory(cfg); Directory.CreateDirectory(proj);
        return (cfg, proj);
    }

    private static string KiloFile(TempDir t) => Path.Combine(Dirs(t).Cfg, "kilo.json");

    // ---- detection ------------------------------------------------------------------------

    [RealKiloFact]
    public void Detects_Kilo_AndReadsItsVersion()
    {
        Assert.True(Cli.IsInstalled);
        Assert.EndsWith("kilo.exe", Cli.Executable!, StringComparison.OrdinalIgnoreCase);
        Assert.Matches(@"^\d+\.\d+\.\d+", Cli.Version ?? "");
    }

    [Fact]
    public void ExplicitMissingPath_MeansNotInstalled()
    {
        var cli = new KiloCli(Path.Combine(Path.GetTempPath(), "no-such-kilo.exe"));
        Assert.False(cli.IsInstalled);
        var r = cli.CheckConfig("{}");
        Assert.False(r.Ran);
    }

    // ---- Kilo's own validation ----------------------------------------------------------------

    [RealKiloFact]
    public void CheckConfig_AcceptsGoodConfig_RejectsBadOnes()
    {
        Assert.True(Cli.CheckConfig("""{ "$schema": "https://app.kilo.ai/config.json" }""") is { Ran: true, Valid: true });

        var unknownRoot = Cli.CheckConfig("""{ "providers": {} }""");
        Assert.True(unknownRoot is { Ran: true, Valid: false });
        Assert.Contains("Unrecognized key: providers", unknownRoot.Message);

        var wrongType = Cli.CheckConfig("""{ "mcp": { "x": { "type": "local", "command": "not-an-array" } } }""");
        Assert.True(wrongType is { Ran: true, Valid: false });
        Assert.Contains("command", wrongType.Message);

        Assert.True(Cli.CheckConfig("""{ "mcp": """) is { Ran: true, Valid: false });          // malformed
        Assert.True(Cli.CheckConfig("""{ "provider": { "p": { "models": { "m": { "limit": { "context": "big" } } } } } }""")
                    is { Ran: true, Valid: false });
    }

    [RealKiloFact]
    public void CheckConfig_Message_NeverLeaksTempPathOrSecrets()
    {
        var key = "sk-" + "abcdefghijklmnopqrstuvwxyz";
        var r = Cli.CheckConfig($$"""{ "providers": {}, "provider": { "p": { "options": { "apiKey": "{{key}}" } } } }""");
        Assert.DoesNotContain("llamalauncher-kilo-check", r.Message);
        Assert.DoesNotContain(key, r.Message);
    }

    // ---- model + provider ----------------------------------------------------------------------

    [RealKiloFact]
    public void SyncedModel_IsRegisteredByKilo_WithLimitsToolCallsAndVision()
    {
        using var t = new TempDir();
        var (cfg, proj) = Dirs(t);
        var path = Path.Combine(cfg, "kilo.json");
        var svc = new KiloSyncService(Cli);

        var a = svc.Sync(path, "vis-model", "Vision model", 49152, "0.0.0.0", 8080, vision: true);
        var b = svc.Sync(path, "text-model", "Text model", 32768, "0.0.0.0", 8080, vision: false,
                         switchActiveModel: false);
        Assert.True(a.Ok && a.Wrote, a.Message);
        Assert.True(b.Ok && b.Wrote, b.Message);
        Assert.Contains("checked with kilo config check", a.Message);

        var (exit, output) = RealKilo.Run(cfg, proj, "models", "llama-local", "--verbose");
        Assert.Equal(0, exit);
        var models = new Dictionary<string, JsonNode>();
        foreach (Match m in Regex.Matches(output, @"(?m)^llama-local/(\S+)\s*$"))
            models[m.Groups[1].Value] = RealKilo.ParseJsonFrom(output, m.Index + m.Length);

        Assert.True(models["vis-model"]["capabilities"]!["input"]!["image"]!.GetValue<bool>());
        Assert.True(models["vis-model"]["capabilities"]!["attachment"]!.GetValue<bool>());
        Assert.False(models["text-model"]["capabilities"]!["input"]!["image"]!.GetValue<bool>());
        Assert.True(models["text-model"]["capabilities"]!["toolcall"]!.GetValue<bool>());
        Assert.Equal(49152, models["vis-model"]["limit"]!["context"]!.GetValue<int>());
        Assert.Equal(12288, models["vis-model"]["limit"]!["output"]!.GetValue<int>());
        Assert.Equal(32768, models["text-model"]["limit"]!["context"]!.GetValue<int>());
        Assert.Equal("Vision model", models["vis-model"]["name"]!.GetValue<string>());
    }

    [RealKiloFact]
    public void ExistingKiloConfig_SurvivesSync_AndKiloStillLoadsIt()
    {
        using var t = new TempDir();
        var (cfg, proj) = Dirs(t);
        var path = Path.Combine(cfg, "kilo.json");
        File.WriteAllText(path, """
        {
          "$schema": "https://app.kilo.ai/config.json",
          "mcp": { "rea": { "type": "local", "command": ["node", "rea.mjs"], "enabled": false,
                            "environment": { "JAVA_HOME": "C:\\jdk\\" } } }
        }
        """);

        var r = new KiloSyncService(Cli).Sync(path, "qwen", "Qwen", 65536, "127.0.0.1", 8081);
        Assert.True(r.Ok, r.Message);

        var (exit, output) = RealKilo.Run(cfg, proj, "config", "check");
        Assert.Equal(0, exit);
        var (_, dump) = RealKilo.Run(cfg, proj, "debug", "config");
        var resolved = RealKilo.ParseJsonFrom(dump);
        Assert.Equal("llama-local/qwen", resolved["model"]!.GetValue<string>());
        Assert.Equal("node", resolved["mcp"]!["rea"]!["command"]![0]!.GetValue<string>());
        Assert.False(resolved["mcp"]!["rea"]!["enabled"]!.GetValue<bool>());
        Assert.Equal("http://127.0.0.1:8081/v1", resolved["provider"]!["llama-local"]!["options"]!["baseURL"]!.GetValue<string>());
    }

    // ---- MCP: written config vs what Kilo actually does with it ------------------------------------

    private static string Mini => Path.Combine(AppContext.BaseDirectory, "Fixtures", "mini-mcp.mjs").Replace('\\', '/');

    private static Dictionary<string, string> McpStatus(string cfg, string proj)
    {
        var (_, output) = RealKilo.Run(cfg, proj, "mcp", "list");
        var result = new Dictionary<string, string>();
        foreach (Match m in Regex.Matches(output, @"(?m)(\S+)\s+(connected|disabled|failed|needs_auth|needs_client_registration)\s*$"))
            result[m.Groups[1].Value] = m.Groups[2].Value;
        if (result.Count == 0)
            throw new InvalidOperationException("No MCP status lines parsed from kilo mcp list output: [" + output + "]");
        return result;
    }

    [RealKiloFact]
    public void McpToggles_ReallyConnectAndDisconnectServersInKilo()
    {
        if (Environment.GetEnvironmentVariable("PATH") is not { } p || !p.Split(';').Any(d => File.Exists(Path.Combine(d, "node.exe"))))
            return; // node needed for the fixture server; the unit tests cover the file contents

        using var t = new TempDir();
        var (cfg, proj) = Dirs(t);
        var path = Path.Combine(cfg, "kilo.json");
        var svc = new KiloSyncService(Cli);
        IReadOnlyList<LlamaLauncher.Models.McpServerDefinition> catalog =
        [
            TestCatalog.Local("good", "mini-mcp", "node", Mini),
            TestCatalog.Local("broken", "no-such-binary-xyz", "no-such-binary-xyz-llt"),
        ];

        // Enabled in the file -> Kilo connects the good one; the broken one is reported as failed.
        Assert.True(svc.ApplyFeatures(path, new KiloFeatures(catalog, TestCatalog.Ids("good", "broken"))).Ok);
        var on = McpStatus(cfg, proj);
        Assert.Equal("connected", on["good"]);
        Assert.Equal("failed", on["broken"]);

        // Unchecked -> disabled, not deleted, and Kilo no longer starts them.
        Assert.True(svc.ApplyFeatures(path, new KiloFeatures(catalog, TestCatalog.Ids())).Wrote);
        var off = McpStatus(cfg, proj);
        Assert.Equal("disabled", off["good"]);
        Assert.Equal("disabled", off["broken"]);
        Assert.NotNull(Json.Read(path)["mcp"]!["good"]);
    }

    [RealKiloFact]
    public void McpServersLayout_IsAlsoUnderstoodByKilo()
    {
        if (Environment.GetEnvironmentVariable("PATH") is not { } p || !p.Split(';').Any(d => File.Exists(Path.Combine(d, "node.exe"))))
            return;

        using var t = new TempDir();
        var (cfg, proj) = Dirs(t);
        var path = Path.Combine(cfg, "kilo.json");
        File.WriteAllText(path, """{ "mcp": { "servers": { "placeholder": { "type": "local", "command": ["node","-e","1"], "disabled": true } } } }""");
        var catalog = new[] { TestCatalog.Local("good", "mini-mcp", "node", Mini) };

        var r = new KiloSyncService(Cli).ApplyFeatures(path, new KiloFeatures(catalog, TestCatalog.Ids("good")));
        Assert.True(r.Ok, r.Message);
        Assert.NotNull(Json.Read(path)["mcp"]!["servers"]!["good"]);

        var status = McpStatus(cfg, proj);
        Assert.Equal("connected", status["good"]);
        Assert.Equal("disabled", status["placeholder"]);
    }

    // ---- permissions: written config vs the rules Kilo resolves for its agents -----------------------

    /// <summary>The action of the last rule that matches this tool with the catch-all pattern (last match wins).</summary>
    private static string? Effective(string cfg, string proj, string agent, string tool)
    {
        var (_, output) = RealKilo.Run(cfg, proj, "debug", "agent", agent);
        var rules = RealKilo.ParseJsonFrom(output)["permission"]!.AsArray();
        string? action = null;
        foreach (var r in rules)
            if ((r!["permission"]!.GetValue<string>() == tool || r["permission"]!.GetValue<string>() == "*")
                && r["pattern"]!.GetValue<string>() == "*")
                action = r["action"]!.GetValue<string>();
        return action;
    }

    [RealKiloFact]
    public void GranularPermissions_ReachKilosResolvedRules_ButReadOnlyAgentsStayReadOnly()
    {
        using var t = new TempDir();
        var (cfg, proj) = Dirs(t);
        var path = Path.Combine(cfg, "kilo.json");
        var features = new KiloFeatures([], TestCatalog.Ids(), false, new Dictionary<string, string>
        {
            ["bash"] = "deny", ["webfetch"] = "ask", ["edit"] = "allow", ["external_directory"] = "deny"
        });

        var r = new KiloSyncService(Cli).ApplyFeatures(path, features);
        Assert.True(r.Ok, r.Message);

        Assert.Equal("deny", Effective(cfg, proj, "code", "bash"));
        Assert.Equal("ask", Effective(cfg, proj, "code", "webfetch"));
        Assert.Equal("allow", Effective(cfg, proj, "code", "edit"));
        Assert.Equal("deny", Effective(cfg, proj, "code", "external_directory"));
        // plan/ask are read-only by design; a global "allow edit" must not lift that.
        Assert.Equal("deny", Effective(cfg, proj, "plan", "edit"));
        Assert.Equal("deny", Effective(cfg, proj, "ask", "edit"));
    }

    [RealKiloFact]
    public void Yolo_AllowsEverythingForCodeAgent_AndOffRestoresKilosDefaults()
    {
        using var t = new TempDir();
        var (cfg, proj) = Dirs(t);
        var path = Path.Combine(cfg, "kilo.json");
        var svc = new KiloSyncService(Cli);

        Assert.Equal("ask", Effective(cfg, proj, "code", "bash"));       // Kilo's own default (no file yet)

        Assert.True(svc.ApplyFeatures(path, new KiloFeatures([], TestCatalog.Ids(), YoloDangerous: true)).Ok);
        foreach (var tool in new[] { "bash", "edit", "write", "webfetch", "external_directory", "doom_loop", "question" })
            Assert.Equal("allow", Effective(cfg, proj, "code", tool));
        Assert.Equal("deny", Effective(cfg, proj, "plan", "bash"));       // plan stays read-only
        Assert.Equal("deny", Effective(cfg, proj, "ask", "edit"));

        Assert.True(svc.ApplyFeatures(path, new KiloFeatures([], TestCatalog.Ids(), YoloDangerous: false)).Ok);
        Assert.Null(Json.Read(path)["permission"]);
        Assert.Equal("ask", Effective(cfg, proj, "code", "bash"));
    }
}
