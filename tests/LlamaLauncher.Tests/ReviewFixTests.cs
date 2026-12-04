using System.Text.Json.Nodes;
using Avalonia.Headless.XUnit;
using LlamaLauncher.Services;
using LlamaLauncher.ViewModels;
using Xunit;

namespace LlamaLauncher.Tests;

/// <summary>
/// Covers the fixes made when PR #15 and PR #16 were combined: the GitHub server staying on after a
/// model load, Kilo YOLO restoring the permission block it replaced, and OpenCode's GitHub result flag.
/// </summary>
public class ReviewFixTests
{
    private const string Token = "ghp_" + "REVIEWFIXREVIEWFIXREVIEWFIXREVIEWFIX1";

    /// <summary>A view model whose Agent tools list holds the real catalog, all unticked.</summary>
    private static MainViewModel VmWithCatalog(string? kiloPath = null, string? openCodePath = null)
    {
        var vm = new MainViewModel
        {
            KiloPath = kiloPath ?? "", OpenCodePath = openCodePath ?? "",
            UseKilo = kiloPath is not null, UseOpenCode = openCodePath is not null
        };
        vm.McpServers.Clear();
        foreach (var def in McpCatalog.All)
            vm.McpServers.Add(new McpOption(def, isEnabled: false));
        return vm;
    }

    private static KiloFeatures FeaturesFrom(MainViewModel vm)
        => new(McpCatalog.All,
               new HashSet<string>(vm.McpServers.Where(o => o.IsEnabled).Select(o => o.Id), StringComparer.OrdinalIgnoreCase));

    private static JsonObject? GitHubEntry(string path)
        => Json.Read(path)["mcp"]?["github"] as JsonObject;

    // ---- GitHub stays on after the next load -------------------------------------------

    [AvaloniaFact]
    public async Task AddingGitHubAuth_TicksGitHub_SoTheNextKiloSyncKeepsItEnabled()
    {
        using var t = new TempDir();
        using var api = new FakeGitHubApi(_ => (200, """{"login":"octo"}""", "repo"));
        var kilo = t.File("kilo.json");
        var vm = VmWithCatalog(kiloPath: kilo);
        vm.UseGitHubService(new GitHubAuthService(new FakeUserEnvironment(), new KiloSyncService(null),
                                                  new OpenCodeSyncService(), new FakeClaudeCli(), new HttpClient(), api.Url));
        vm.GitHubToken = Token;
        vm.GitHubKilo = true;

        vm.AddGitHubAuthCommand.Execute(null);
        for (var i = 0; i < 100 && (vm.GitHubBusy || vm.GitHubResult is "" or "Working…"); i++)
        {
            Avalonia.Threading.Dispatcher.UIThread.RunJobs();
            await Task.Delay(50);
        }

        Assert.True(vm.McpServers.Single(o => o.Id == "github").IsEnabled, vm.GitHubResult);
        Assert.Contains("Agent tools: GitHub is now ticked", vm.GitHubResult);
        Assert.True(GitHubEntry(kilo)!["enabled"]!.GetValue<bool>());

        // What a model load (or "Apply tools to Kilo now") writes next.
        var r = new KiloSyncService(null).ApplyFeatures(kilo, FeaturesFrom(vm));
        Assert.True(r.Ok, r.Message);
        Assert.True(GitHubEntry(kilo)!["enabled"]!.GetValue<bool>());
    }

    [Fact]
    public void WithoutTheTick_ALoadDisablesTheGitHubServer_WhichIsWhyTheCardTicksIt()
    {
        using var t = new TempDir();
        var kilo = t.File("kilo.json");
        Assert.True(new KiloSyncService(null).ApplyGitHubAuth(kilo).Ok);

        var vm = VmWithCatalog(kiloPath: kilo);
        new KiloSyncService(null).ApplyFeatures(kilo, FeaturesFrom(vm));
        Assert.False(GitHubEntry(kilo)!["enabled"]!.GetValue<bool>());
    }

    [Fact]
    public void KeepTicked_OnlyWhenKiloOrOpenCodeSucceeded()
    {
        var vm = VmWithCatalog();
        Assert.Null(vm.KeepGitHubToolTicked(new HashSet<GitHubAuthService.Tool> { GitHubAuthService.Tool.ClaudeCode }));
        Assert.False(vm.McpServers.Single(o => o.Id == "github").IsEnabled);

        Assert.NotNull(vm.KeepGitHubToolTicked(new HashSet<GitHubAuthService.Tool> { GitHubAuthService.Tool.OpenCode }));
        Assert.True(vm.McpServers.Single(o => o.Id == "github").IsEnabled);

        // Already ticked: nothing more to say.
        Assert.Null(vm.KeepGitHubToolTicked(new HashSet<GitHubAuthService.Tool> { GitHubAuthService.Tool.Kilo }));
    }

    [Fact]
    public void Remove_UnticksGitHub_OnlyWhenNoSyncedToolStillUsesIt()
    {
        var vm = VmWithCatalog(kiloPath: "k.json", openCodePath: "o.json");
        var option = vm.McpServers.Single(o => o.Id == "github");
        option.IsEnabled = true;

        // Removed from Kilo only; OpenCode is set up too, so it stays ticked and says why.
        var note = vm.UntickGitHubToolIfUnused(new HashSet<GitHubAuthService.Tool> { GitHubAuthService.Tool.Kilo });
        Assert.True(option.IsEnabled);
        Assert.Contains("still ticked because OpenCode", note);

        // Removed from both.
        note = vm.UntickGitHubToolIfUnused(new HashSet<GitHubAuthService.Tool>
            { GitHubAuthService.Tool.Kilo, GitHubAuthService.Tool.OpenCode });
        Assert.False(option.IsEnabled);
        Assert.Contains("unticked", note);
    }

    [Fact]
    public void Remove_FromClaudeCodeOnly_LeavesTheTickAlone()
    {
        var vm = VmWithCatalog(kiloPath: "k.json");
        var option = vm.McpServers.Single(o => o.Id == "github");
        option.IsEnabled = true;
        Assert.Null(vm.UntickGitHubToolIfUnused(new HashSet<GitHubAuthService.Tool> { GitHubAuthService.Tool.ClaudeCode }));
        Assert.True(option.IsEnabled);
    }

    // ---- OpenCode GitHub result flag ------------------------------------------------------

    [Fact]
    public void OpenCodeGitHub_UpToDate_IsOk_ButNotChanged()
    {
        using var t = new TempDir();
        var oc = t.File("opencode.json");
        var first = new OpenCodeSyncService().ApplyGitHubAuth(oc);
        Assert.True(first.Ok); Assert.True(first.Changed);

        var again = new OpenCodeSyncService().ApplyGitHubAuth(oc);
        Assert.True(again.Ok); Assert.False(again.Changed);
    }

    [Fact]
    public void OpenCodeGitHub_RemoveWithNoFile_IsOk()
    {
        using var t = new TempDir();
        var r = new OpenCodeSyncService().RemoveGitHubAuth(t.File("opencode.json"));
        Assert.True(r.Ok); Assert.False(r.Changed);
    }

    [Fact]
    public void OpenCodeGitHub_UnreadableFile_IsNotOk()
    {
        using var t = new TempDir();
        var oc = t.Write("opencode.json", "[1, 2, 3]");
        var r = new OpenCodeSyncService().ApplyGitHubAuth(oc);
        Assert.False(r.Ok);
        Assert.Equal("[1, 2, 3]", File.ReadAllText(oc));
    }

    // ---- Kilo YOLO stash -----------------------------------------------------------------

    private static KiloFeatures Yolo(bool on) => new([], new HashSet<string>(), YoloDangerous: on);

    [Fact]
    public void KiloYolo_OnThenOff_RestoresTheUsersPermissionBlock()
    {
        using var t = new TempDir();
        var kilo = t.Write("kilo.json", """{ "permission": { "bash": { "git *": "allow", "*": "ask" }, "edit": "deny" } }""");
        var svc = new KiloSyncService(null);

        var on = svc.ApplyFeatures(kilo, Yolo(true));
        Assert.True(on.Ok, on.Message);
        Assert.Contains("comes back when YOLO is turned off", on.Message);
        Assert.Equal("allow", Json.Str(Json.Read(kilo)["permission"]!["bash"]));
        Assert.True(File.Exists(AgentConfigFile.StashPath(kilo)));

        var off = svc.ApplyFeatures(kilo, Yolo(false));
        Assert.True(off.Ok, off.Message);
        Assert.Contains("restored", off.Message);
        var perm = Json.Read(kilo)["permission"]!;
        Assert.Equal("allow", Json.Str(perm["bash"]!["git *"]));
        Assert.Equal("ask", Json.Str(perm["bash"]!["*"]));
        Assert.Equal("deny", Json.Str(perm["edit"]));
        Assert.False(File.Exists(AgentConfigFile.StashPath(kilo)));
    }

    [Fact]
    public void KiloYolo_OnThenOff_WithNoEarlierBlock_RemovesIt()
    {
        using var t = new TempDir();
        var kilo = t.Write("kilo.json", """{ "model": "x/y" }""");
        var svc = new KiloSyncService(null);
        Assert.True(svc.ApplyFeatures(kilo, Yolo(true)).Ok);
        Assert.True(svc.ApplyFeatures(kilo, Yolo(false)).Ok);
        Assert.Null(Json.Read(kilo)["permission"]);
        Assert.False(File.Exists(AgentConfigFile.StashPath(kilo)));
    }

    [Fact]
    public void KiloYolo_RejectedByKilo_WritesNeitherTheFileNorTheStash()
    {
        using var t = new TempDir();
        const string original = """{ "permission": { "bash": "ask" } }""";
        var kilo = t.Write("kilo.json", original);

        var r = new KiloSyncService(new FakeKiloCli(valid: false, message: "Unrecognized key")).ApplyFeatures(kilo, Yolo(true));

        Assert.False(r.Ok);
        Assert.Equal(original, File.ReadAllText(kilo));
        Assert.False(File.Exists(AgentConfigFile.StashPath(kilo)));
    }
}
