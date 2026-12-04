using System.Collections.Generic;
using System.IO;
using System.Linq;
using LlamaLauncher.Services;
using Xunit;

namespace LlamaLauncher.Tests;

/// <summary>
/// Fixes from the review against Kilo 7.8.43's source: agent models (Kilo prefers a remembered
/// per-agent pick over the top-level model), the first-byte timeout on the local provider, and
/// warnings for MCP servers Kilo cannot start.
/// </summary>
[Collection("env")]   // one test changes PATH
public class KiloCompatibilityTests
{
    /// <summary>Every command exists and every variable is set, unless listed.</summary>
    private static KiloSyncService Svc(IEnumerable<string>? missingCommands = null, bool tokenSet = true)
    {
        var missing = new HashSet<string>(missingCommands ?? [], StringComparer.OrdinalIgnoreCase);
        return new KiloSyncService(null, cmd => !missing.Contains(cmd), _ => tokenSet);
    }

    private static KiloSyncService.Result Sync(KiloSyncService svc, string path, KiloFeatures? features = null)
        => svc.Sync(path, "qwen", "Qwen profile", 32768, "0.0.0.0", 8080, features);

    private static KiloFeatures Features(params string[] ids)
        => new(McpCatalog.All, new HashSet<string>(ids, StringComparer.OrdinalIgnoreCase));

    // ---- agent models -------------------------------------------------------------------

    [Fact]
    public void Sync_PointsEveryPrimaryAgentAtTheModel()
    {
        using var t = new TempDir();
        var path = t.File("kilo.json");

        var r = Sync(Svc(), path);

        Assert.True(r.Ok, r.Message);
        var agents = Json.Read(path)["agent"]!;
        foreach (var name in KiloSyncService.PrimaryAgents)
            Assert.Equal("llama-local/qwen", Json.Str(agents[name]!["model"]));
        Assert.Null(agents["general"]);                         // subagents follow their parent
        Assert.Contains("Kilo agents use it too", r.Message);
    }

    [Fact]
    public void Sync_UpdatesAgentsOnAnEarlierLocalModel_KeepsAnAgentTheUserSetElsewhere()
    {
        using var t = new TempDir();
        var path = t.Write("kilo.json", """
        { "agent": {
            "code": { "model": "llama-local/old-alias", "steps": 50 },
            "plan": { "model": "anthropic/claude-sonnet-4" },
            "ask":  { "disable": true }
        } }
        """);

        var r = Sync(Svc(), path);

        var agents = Json.Read(path)["agent"]!;
        Assert.Equal("llama-local/qwen", Json.Str(agents["code"]!["model"]));
        Assert.Equal(50, agents["code"]!["steps"]!.GetValue<int>());                   // rest of the entry kept
        Assert.Equal("anthropic/claude-sonnet-4", Json.Str(agents["plan"]!["model"]));  // the user's choice
        Assert.Null(agents["ask"]!["model"]);                                           // disabled agent untouched
        Assert.Contains("except ones you set to another model: plan (anthropic/claude-sonnet-4)", r.Message);
    }

    [Fact]
    public void Sync_UsesAnExistingBuildEntry_ForTheCodeAgent()
    {
        using var t = new TempDir();
        var path = t.Write("kilo.json", """{ "agent": { "build": { "temperature": 0.2 } } }""");

        Sync(Svc(), path);

        var agents = Json.Read(path)["agent"]!;
        Assert.Equal("llama-local/qwen", Json.Str(agents["build"]!["model"]));
        Assert.Null(agents["code"]);           // Kilo maps build to code; both would overwrite each other
    }

    [Fact]
    public void Sync_WithoutSwitchingTheActiveModel_LeavesAgentsAlone()
    {
        using var t = new TempDir();
        var path = t.Write("kilo.json", "{}");

        Svc().Sync(path, "qwen", "n", 32768, "127.0.0.1", 8080, switchActiveModel: false);

        Assert.Null(Json.Read(path)["agent"]);
    }

    [Fact]
    public void Sync_TwiceIsStillIdempotent()
    {
        using var t = new TempDir();
        var path = t.File("kilo.json");
        Assert.True(Sync(Svc(), path).Wrote);
        Assert.False(Sync(Svc(), path).Wrote);
    }

    // ---- first-byte timeout ---------------------------------------------------------------

    [Fact]
    public void OwnProvider_GetsTimeoutOff_UserValuesAndForeignProvidersAreKept()
    {
        using var t = new TempDir();
        var fresh = t.File("fresh.json");
        Sync(Svc(), fresh);
        Assert.False(Json.Read(fresh)["provider"]!["llama-local"]!["options"]!["timeout"]!.GetValue<bool>());

        // An older LlamaLauncher provider without the key gets it once.
        var older = t.Write("older.json", """
        { "provider": { "llama-local": { "npm": "@ai-sdk/openai-compatible",
            "options": { "baseURL": "http://127.0.0.1:8080/v1", "apiKey": "local" }, "models": {} } } }
        """);
        var r = Sync(Svc(), older);
        Assert.Contains("request timeout off", r.Message);
        Assert.False(Json.Read(older)["provider"]!["llama-local"]!["options"]!["timeout"]!.GetValue<bool>());

        var mine = t.Write("mine.json", """
        { "provider": { "llama-local": { "options": { "baseURL": "http://127.0.0.1:8080/v1", "timeout": 600000 }, "models": {} } } }
        """);
        Sync(Svc(), mine);
        Assert.Equal(600000, Json.Read(mine)["provider"]!["llama-local"]!["options"]!["timeout"]!.GetValue<int>());

        var foreign = t.Write("foreign.json", """
        { "provider": { "llamacpp": { "options": { "baseURL": "http://127.0.0.1:8080/v1" }, "models": {} } } }
        """);
        Sync(Svc(), foreign);
        Assert.Null(Json.Read(foreign)["provider"]!["llamacpp"]!["options"]!["timeout"]);
    }

    // ---- MCP warnings ---------------------------------------------------------------------

    [Fact]
    public void Mcp_ServerWhoseCommandIsMissing_IsNamed_OthersAreNot()
    {
        using var t = new TempDir();
        var path = t.File("kilo.json");

        var r = Sync(Svc(missingCommands: ["roslyn-mcp", "dnx"]), path,
                     Features("roslyn", "nuget", "sequential-thinking", "microsoft-learn"));

        Assert.True(r.Ok, r.Message);
        Assert.Contains("Kilo cannot start these MCP servers", r.Message);
        Assert.Contains("roslyn needs \"roslyn-mcp\"", r.Message);
        Assert.Contains("nuget needs \"dnx\"", r.Message);
        Assert.DoesNotContain("sequential-thinking needs", r.Message);   // npx is there
        Assert.DoesNotContain("microsoft-learn needs", r.Message);       // remote: nothing to start
        // The servers are still written; the warning only explains Kilo's "failed" status.
        Assert.NotNull(Json.Read(path)["mcp"]!["roslyn"]);
    }

    [Fact]
    public void Mcp_UntickedServer_WithAMissingCommand_IsNotMentioned()
    {
        using var t = new TempDir();
        var r = Sync(Svc(missingCommands: ["roslyn-mcp"]), t.File("kilo.json"), Features("microsoft-learn"));
        Assert.DoesNotContain("cannot start", r.Message);
    }

    [Fact]
    public void Mcp_GitHubWithoutItsTokenVariable_IsWarned_NeverShowingAValue()
    {
        using var t = new TempDir();
        var r = Svc(tokenSet: false).ApplyFeatures(t.File("kilo.json"), Features("github"));
        Assert.Contains($"{GitHubMcp.EnvVar} is not set", r.Message);

        var ok = Svc(tokenSet: true).ApplyFeatures(t.File("kilo2.json"), Features("github"));
        Assert.DoesNotContain("is not set", ok.Message);
    }

    [Theory]
    [InlineData(@"\\wsl$\Ubuntu\home\me\.config\kilo\kilo.json")]
    [InlineData(@"\\wsl.localhost\Ubuntu\home\me\.config\kilo\kilo.json")]
    public void Mcp_ConfigInsideWsl_IsNotCheckedAgainstThisPc(string path)
    {
        Assert.True(KiloSyncService.RunsInWsl(path));
        var warnings = Svc(missingCommands: ["roslyn-mcp"], tokenSet: false).McpWarnings(Features("roslyn", "github"), path);
        Assert.Equal(string.Empty, warnings);
    }

    // ---- command lookup -----------------------------------------------------------------

    [Fact]
    public void CommandLocator_FindsAFileOnPath_AndNotAMissingOne()
    {
        using var t = new TempDir();
        var name = "llt-fake-tool";
        var file = t.Write(OperatingSystem.IsWindows() ? name + ".cmd" : name, "echo hi");
        var oldPath = Environment.GetEnvironmentVariable("PATH");
        try
        {
            Environment.SetEnvironmentVariable("PATH", t.Path + Path.PathSeparator + oldPath);
            Assert.Equal(file, CommandLocator.Find(name), ignoreCase: OperatingSystem.IsWindows());
            Assert.Null(CommandLocator.Find("llt-no-such-tool-" + Guid.NewGuid().ToString("N")));
        }
        finally
        {
            Environment.SetEnvironmentVariable("PATH", oldPath);
        }
    }
}
