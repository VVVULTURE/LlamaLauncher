using System.Text.Json.Nodes;
using LlamaLauncher.Services;
using LlamaLauncher.ViewModels;
using Xunit;

namespace LlamaLauncher.Tests;

/// <summary>The "Read-only GitHub access" switch: X-MCP-Readonly in each tool, and reusing the stored token.</summary>
public class GitHubReadOnlyTests
{
    private const string Token = "ghp_" + "READONLYREADONLYREADONLYREADONLY0001";
    private const string Header = GitHubMcp.ReadOnlyHeader;

    private static readonly HashSet<GitHubAuthService.Tool> ClaudeOnly = [GitHubAuthService.Tool.ClaudeCode];

    private static JsonObject Entry(string path) => Json.Read(path)["mcp"]!["github"]!.AsObject();

    private static (GitHubAuthService Svc, FakeUserEnvironment Env, FakeClaudeCli Claude) Make(FakeGitHubApi api)
    {
        var env = new FakeUserEnvironment();
        var claude = new FakeClaudeCli();
        var svc = new GitHubAuthService(env, new KiloSyncService(new FakeKiloCli(true, "")), new OpenCodeSyncService(),
                                        claude, new HttpClient(), api.Url);
        return (svc, env, claude);
    }

    private static FakeGitHubApi OkApi() => new(_ => (200, """{"login":"octo"}""", "repo"));

    // ---- Kilo / OpenCode files -------------------------------------------------------------

    [Fact]
    public void Kilo_ReadOnly_AddsTheHeader_AndTurningItOff_RemovesIt()
    {
        using var t = new TempDir();
        var kilo = t.File("kilo.json");
        var svc = new KiloSyncService(null);

        var on = svc.ApplyGitHubAuth(kilo, readOnly: true);
        Assert.True(on.Ok, on.Message);
        Assert.Equal("true", Json.Str(Entry(kilo)["headers"]![Header]));
        Assert.Equal("Bearer {env:GITHUB_PERSONAL_ACCESS_TOKEN}", Json.Str(Entry(kilo)["headers"]!["Authorization"]));
        Assert.Contains("read-only", on.Message);

        var again = svc.ApplyGitHubAuth(kilo, readOnly: true);
        Assert.True(again.Ok); Assert.False(again.Wrote);

        var off = svc.ApplyGitHubAuth(kilo, readOnly: false);
        Assert.True(off.Wrote, off.Message);
        Assert.Null(Entry(kilo)["headers"]![Header]);
        Assert.Contains("read and write", off.Message);
    }

    [Fact]
    public void OpenCode_ReadOnly_AddsAndRemovesTheHeader()
    {
        using var t = new TempDir();
        var oc = t.File("opencode.json");
        var svc = new OpenCodeSyncService();

        Assert.True(svc.ApplyGitHubAuth(oc, readOnly: true).Changed);
        Assert.Equal("true", Json.Str(Entry(oc)["headers"]![Header]));
        Assert.False(svc.ApplyGitHubAuth(oc, readOnly: true).Changed);

        Assert.True(svc.ApplyGitHubAuth(oc, readOnly: false).Changed);
        Assert.Null(Entry(oc)["headers"]![Header]);
    }

    [Fact]
    public void ReadOnlyEntry_IsStillRecognisedAsOurs_WhenRemoved()
    {
        using var t = new TempDir();
        var kilo = t.File("kilo.json");
        var svc = new KiloSyncService(null);
        Assert.True(svc.ApplyGitHubAuth(kilo, readOnly: true).Ok);

        var r = svc.RemoveGitHubAuth(kilo);
        Assert.True(r.Ok, r.Message);
        Assert.Null(Json.Read(kilo)["mcp"]!["github"]);
    }

    [Fact]
    public void LegacyLocalServer_GetsTheReadOnlyEnvironmentVariable()
    {
        using var t = new TempDir();
        var oc = t.Write("opencode.json", """
        { "mcp": { "github": { "type":"local","command":["npx","-y","@modelcontextprotocol/server-github"],
                   "enabled": true, "environment": { "GITHUB_PERSONAL_ACCESS_TOKEN": "{env:GITHUB_PERSONAL_ACCESS_TOKEN}" } } } }
        """);
        Assert.True(new OpenCodeSyncService().ApplyGitHubAuth(oc, readOnly: true).Changed);
        Assert.Equal("true", Json.Str(Entry(oc)["environment"]![GitHubMcp.ReadOnlyEnvVar]));
        Assert.Null(Entry(oc)["headers"]);

        Assert.True(new OpenCodeSyncService().ApplyGitHubAuth(oc, readOnly: false).Changed);
        Assert.Null(Entry(oc)["environment"]![GitHubMcp.ReadOnlyEnvVar]);
    }

    [Fact]
    public void ALoad_DoesNotTouchTheReadOnlyHeader()
    {
        using var t = new TempDir();
        var kilo = t.File("kilo.json");
        Assert.True(new KiloSyncService(null).ApplyGitHubAuth(kilo, readOnly: true).Ok);

        var features = new KiloFeatures(McpCatalog.All, TestCatalog.Ids("github"));
        Assert.True(new KiloSyncService(null).ApplyFeatures(kilo, features).Ok);
        Assert.Equal("true", Json.Str(Entry(kilo)["headers"]![Header]));
    }

    // ---- Claude Code -------------------------------------------------------------------------

    [Fact]
    public async Task Claude_ReadOnly_SendsTheHeader_IsIdempotent_AndIsReAddedWhenSwitched()
    {
        using var api = OkApi();
        var (svc, _, claude) = Make(api);

        var on = await svc.AddAsync(Token, ClaudeOnly, null, null, readOnly: true);
        Assert.True(on.Ok, string.Join("\n", on.Lines));
        Assert.Equal("true", claude.Servers["github"].ReadOnly);
        Assert.Equal(["add github"], claude.Calls);

        var same = await svc.AddAsync(Token, ClaudeOnly, null, null, readOnly: true);
        Assert.True(same.Ok);
        Assert.Equal(["add github"], claude.Calls);                                   // nothing to do
        Assert.Contains(same.Lines, l => l.Contains("already set up (read-only"));

        var off = await svc.AddAsync(Token, ClaudeOnly, null, null, readOnly: false);
        Assert.True(off.Ok, string.Join("\n", off.Lines));
        Assert.Equal(["add github", "remove github", "add github"], claude.Calls);
        Assert.Equal("", claude.Servers["github"].ReadOnly);
        Assert.Equal("Bearer ${GITHUB_PERSONAL_ACCESS_TOKEN}", claude.Servers["github"].Authorization);
        Assert.Contains(off.Lines, l => l.Contains("switched to read and write"));
    }

    // ---- Reusing the stored token ----------------------------------------------------------

    [Fact]
    public async Task BlankToken_ReusesTheStoredOne_AndDoesNotRewriteTheVariable()
    {
        using var t = new TempDir();
        using var api = OkApi();
        var (svc, env, _) = Make(api);
        env.Values[GitHubAuthService.EnvVar] = Token;
        var kilo = t.File("kilo.json");

        var report = await svc.AddAsync("", new HashSet<GitHubAuthService.Tool> { GitHubAuthService.Tool.Kilo },
                                        kilo, null, readOnly: true);

        Assert.True(report.Ok, string.Join("\n", report.Lines));
        Assert.Contains(report.Lines, l => l.Contains("Using the token already stored"));
        Assert.DoesNotContain(report.Lines, l => l.Contains("Token saved"));
        Assert.Equal("Bearer " + Token, api.AuthHeaders.Single());                    // the stored token was checked
        Assert.Equal(Token, env.Values[GitHubAuthService.EnvVar]);
        Assert.DoesNotContain(Token, File.ReadAllText(kilo));
        Assert.All(report.Lines, l => Assert.DoesNotContain(Token, l));
    }

    [Fact]
    public async Task BlankToken_WithNothingStored_AsksForOne()
    {
        using var api = OkApi();
        var (svc, _, _) = Make(api);
        var report = await svc.AddAsync("  ", ClaudeOnly, null, null);
        Assert.False(report.Ok);
        Assert.Equal("Paste your GitHub token first.", report.Lines.Single());
    }

    [Fact]
    public void AddButton_IsEnabledWithAnEmptyBox_OnlyWhenATokenIsStored()
    {
        using var api = OkApi();
        var (svc, env, _) = Make(api);
        var vm = new MainViewModel { GitHubKilo = true, UseKilo = true };

        vm.UseGitHubService(svc);
        Assert.False(vm.AddGitHubAuthCommand.CanExecute(null));

        env.Values[GitHubAuthService.EnvVar] = Token;
        vm.UseGitHubService(svc);                                                       // refreshes the stored-token state
        Assert.True(vm.AddGitHubAuthCommand.CanExecute(null));
        Assert.False(vm.CheckGitHubTokenCommand.CanExecute(null));                     // checking still needs a pasted token
    }

    [Fact]
    public void ReadOnly_IsTheDefault()
    {
        Assert.True(new LlamaLauncher.Models.AppConfig().GitHubReadOnly);
        Assert.True(new MainViewModel().GitHubReadOnly);
    }
}
