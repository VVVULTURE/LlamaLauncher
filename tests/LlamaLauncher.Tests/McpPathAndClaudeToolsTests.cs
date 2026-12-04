using System.Text.Json.Nodes;
using LlamaLauncher.Models;
using LlamaLauncher.Services;
using Xunit;

namespace LlamaLauncher.Tests;

/// <summary>A Claude CLI double backed by an in-memory user-scope mcpServers object.</summary>
public sealed class FakeClaudeToolsCli(bool installed = true)
    : ClaudeCli(installed ? typeof(FakeClaudeToolsCli).Assembly.Location : "does-not-exist")
{
    public JsonObject Servers { get; } = new();
    public List<string> Calls { get; } = [];
    public bool Unreadable { get; set; }
    public HashSet<string> RefuseAdd { get; } = [];

    public override JsonObject? ReadUserServers() => Unreadable ? null : (JsonObject)Servers.DeepClone();

    public override Outcome AddJsonMcp(string name, JsonObject server)
    {
        Calls.Add("add " + name);
        if (RefuseAdd.Contains(name)) return new Outcome(false, "Claude Code refused: nope");
        Servers[name] = server.DeepClone();
        return new Outcome(true, "added");
    }

    public override Outcome RemoveMcp(string name)
    {
        Calls.Add("remove " + name);
        Servers.Remove(name);
        return new Outcome(true, "removed");
    }
}

public class PathQuoteTests
{
    [Theory]
    [InlineData(@"C:\a;C:\Program Files\dotnet"";C:\b", @"C:\Program Files\dotnet""")]
    [InlineData(@"""C:\Program Files\x;C:\b", @"""C:\Program Files\x")]
    [InlineData(@"C:\a;C:\""odd""\b", @"C:\""odd""\b")]
    public void StrayQuote_IsReported(string path, string expected)
        => Assert.Equal([expected], CommandLocator.StrayQuoteEntries(path));

    [Theory]
    [InlineData(@"C:\a;C:\b")]
    [InlineData(@"C:\a;""C:\Program Files\x"";C:\b")]
    [InlineData("")]
    [InlineData(null)]
    public void CleanOrProperlyWrapped_IsNotReported(string? path)
        => Assert.Empty(CommandLocator.StrayQuoteEntries(path));

    [Fact]
    public void Warning_NamesTheEntryAndWhichPath()
    {
        if (!OperatingSystem.IsWindows()) return;
        try
        {
            CommandLocator.RegistryPathOverride = t => t == EnvironmentVariableTarget.Machine
                ? @"C:\Windows;C:\Program Files\dotnet"";C:\Program Files\nodejs\"
                : @"C:\Users\x\AppData\Roaming\npm";
            var w = CommandLocator.PathQuoteWarning();
            Assert.Contains(@"Machine PATH: C:\Program Files\dotnet""", w);
            Assert.DoesNotContain("User PATH", w);
            Assert.Contains("npx", w);

            CommandLocator.RegistryPathOverride = _ => @"C:\Windows;C:\Program Files\nodejs\";
            Assert.Equal(string.Empty, CommandLocator.PathQuoteWarning());
        }
        finally
        {
            CommandLocator.RegistryPathOverride = null;
        }
    }
}

public class ClaudeToolsSyncTests
{
    private static McpServerDefinition Def(string id) => McpCatalog.All.First(d => d.Id == id);

    private static HashSet<string> Ids(params string[] ids) => new(ids, StringComparer.OrdinalIgnoreCase);

    [Fact]
    public void LocalServer_IsWrittenInClaudeCodesStdioLayout()
    {
        var e = ClaudeMcpSync.BuildEntry(Def("sequential-thinking"));
        Assert.Equal("""{"type":"stdio","command":"npx","args":["-y","@modelcontextprotocol/server-sequential-thinking"]}""",
                     e.ToJsonString());
    }

    [Fact]
    public void RemoteServer_IsWrittenAsHttp()
        => Assert.Equal("""{"type":"http","url":"https://mcp.context7.com/mcp"}""",
                        ClaudeMcpSync.BuildEntry(Def("context7")).ToJsonString());

    [Fact]
    public void EnvReferences_UseClaudeSyntax_AndAreNeverResolved()
    {
        Assert.Equal("Bearer ${GITHUB_PERSONAL_ACCESS_TOKEN}",
                     ClaudeMcpSync.ToClaudeReferences("Bearer {env:GITHUB_PERSONAL_ACCESS_TOKEN}"));
        Assert.Equal("plain", ClaudeMcpSync.ToClaudeReferences("plain"));
    }

    [Fact]
    public void Ticked_AreAdded_GitHubIsLeftToTheGitHubCard()
    {
        var cli = new FakeClaudeToolsCli();
        var r = new ClaudeMcpSync(cli).Apply(McpCatalog.All, Ids("playwright", "context7", "github"));

        Assert.True(r.Ok, r.Message);
        Assert.True(r.Changed);
        Assert.Equal(["add context7", "add playwright"], cli.Calls.OrderBy(c => c));
        Assert.Null(cli.Servers["github"]);
        Assert.Contains("Add GitHub authentication", r.Message);
    }

    [Fact]
    public void SecondRun_ChangesNothing()
    {
        var cli = new FakeClaudeToolsCli();
        var sync = new ClaudeMcpSync(cli);
        sync.Apply(McpCatalog.All, Ids("playwright"));
        cli.Calls.Clear();

        var r = sync.Apply(McpCatalog.All, Ids("playwright"));
        Assert.True(r.Ok);
        Assert.False(r.Changed);
        Assert.Empty(cli.Calls);
    }

    [Fact]
    public void ExistingServerUnderAnotherName_IsFoundBySignature_AndNotDuplicated()
    {
        var cli = new FakeClaudeToolsCli();
        cli.Servers["my-browser"] = JsonNode.Parse("""{"type":"stdio","command":"cmd","args":["/c","npx","-y","@playwright/mcp@latest"]}""");

        var r = new ClaudeMcpSync(cli).Apply(McpCatalog.All, Ids("playwright"));
        Assert.Empty(cli.Calls);
        Assert.Contains("1 already there", r.Message);
    }

    [Fact]
    public void Unticked_IsRemovedOnlyWhenItIsExactlyOurs()
    {
        var cli = new FakeClaudeToolsCli();
        cli.Servers["playwright"] = ClaudeMcpSync.BuildEntry(Def("playwright"));
        cli.Servers["context7"] = JsonNode.Parse("""{"type":"http","url":"https://mcp.context7.com/mcp","headers":{"X":"mine"}}""");

        var r = new ClaudeMcpSync(cli).Apply(McpCatalog.All, Ids());
        Assert.Equal(["remove playwright"], cli.Calls);
        Assert.NotNull(cli.Servers["context7"]);
        Assert.Contains("yours, left in place", r.Message);
    }

    [Fact]
    public void GitHubEntry_IsNeverRemovedHere()
    {
        var cli = new FakeClaudeToolsCli();
        cli.Servers["github"] = JsonNode.Parse("""{"type":"http","url":"https://api.githubcopilot.com/mcp/","headers":{"Authorization":"Bearer ${GITHUB_PERSONAL_ACCESS_TOKEN}"}}""");
        new ClaudeMcpSync(cli).Apply(McpCatalog.All, Ids());
        Assert.Empty(cli.Calls);
    }

    [Fact]
    public void NotInstalled_OrUnreadable_ChangesNothing()
    {
        var missing = new FakeClaudeToolsCli(installed: false);
        Assert.False(new ClaudeMcpSync(missing).Apply(McpCatalog.All, Ids("playwright")).Ok);
        Assert.Empty(missing.Calls);

        var unreadable = new FakeClaudeToolsCli { Unreadable = true };
        Assert.False(new ClaudeMcpSync(unreadable).Apply(McpCatalog.All, Ids("playwright")).Ok);
        Assert.Empty(unreadable.Calls);
    }

    [Fact]
    public void RefusedAdd_IsReportedAsFailed_OthersStillApplied()
    {
        var cli = new FakeClaudeToolsCli();
        cli.RefuseAdd.Add("playwright");
        var r = new ClaudeMcpSync(cli).Apply(McpCatalog.All, Ids("playwright", "context7"));
        Assert.False(r.Ok);
        Assert.Contains("FAILED: playwright", r.Message);
        Assert.NotNull(cli.Servers["context7"]);
    }

    [Fact]
    public void ReadUserServers_ReadsTheRealFileLayout_WithoutWriting()
    {
        using var t = new TempDir();
        var file = t.Write(".claude.json", """{"numStartups":3,"mcpServers":{"rea":{"type":"stdio","command":"node","args":["x"]}}}""");
        var before = File.ReadAllText(file);
        var cli = new ClaudeCli(null, new Dictionary<string, string> { ["CLAUDE_CONFIG_DIR"] = t.Path });

        var servers = cli.ReadUserServers();
        Assert.NotNull(servers);
        Assert.Equal("node", servers!["rea"]!["command"]!.GetValue<string>());
        Assert.Equal(before, File.ReadAllText(file));
    }
}

public class KiloProjectFolderNoteTests
{
    [Fact]
    public void GitHubStep_NamesTheFolderNotToStartKiloIn()
    {
        using var t = new TempDir();
        var path = Path.Combine(t.Path, "kilo.json");
        var note = KiloSyncService.ProjectFolderNote(path);
        Assert.Contains($"don't start Kilo in {t.Path}", note);
        Assert.Contains("{env:...}", note);
    }
}

/// <summary>Against the installed Claude Code CLI, in a throw-away CLAUDE_CONFIG_DIR.</summary>
public class ClaudeToolsRealCliTests
{
    [RealClaudeFact]
    public void AddsThenRemoves_InClaudeCodesOwnFile()
    {
        using var t = new TempDir();
        var cli = new ClaudeCli(null, new Dictionary<string, string> { ["CLAUDE_CONFIG_DIR"] = t.Path });
        var sync = new ClaudeMcpSync(cli);
        var ids = new HashSet<string>(["sequential-thinking", "context7"], StringComparer.OrdinalIgnoreCase);

        var first = sync.Apply(McpCatalog.All, ids);
        Assert.True(first.Ok, first.Message);
        var stored = cli.ReadUserServers()!;
        Assert.True(JsonNode.DeepEquals(ClaudeMcpSync.BuildEntry(McpCatalog.All.First(d => d.Id == "sequential-thinking")),
                                        stored["sequential-thinking"]));
        Assert.Equal("https://mcp.context7.com/mcp", stored["context7"]!["url"]!.GetValue<string>());

        var again = sync.Apply(McpCatalog.All, ids);
        Assert.False(again.Changed, again.Message);

        var off = sync.Apply(McpCatalog.All, new HashSet<string>(StringComparer.OrdinalIgnoreCase));
        Assert.True(off.Ok, off.Message);
        Assert.Empty(cli.ReadUserServers()!);
    }
}

public class ClaudeToolsUiTests
{
    [Avalonia.Headless.XUnit.AvaloniaFact]
    public async Task Button_IsShown_AndAppliesTheTickedServers()
    {
        var win = new LlamaLauncher.MainWindow();
        var vm = (LlamaLauncher.ViewModels.MainViewModel)win.DataContext!;
        vm.ConfirmConfigSync = null;                       // no dialog in a test
        var cli = new FakeClaudeToolsCli();
        vm.UseClaudeCliForTools(cli);
        foreach (var o in vm.McpServers) o.IsEnabled = o.Id is "playwright" or "context7";
        win.Show();
        var button = Avalonia.VisualTree.VisualExtensions.GetVisualDescendants(win)
            .OfType<Avalonia.Controls.Button>()
            .Single(b => b.Content as string == "Apply tools to Claude Code now");
        Assert.True(button.IsVisible);
        Assert.True(button.IsEffectivelyEnabled);

        await vm.ApplyClaudeToolsAsync();
        Assert.Equal(["add context7", "add playwright"], cli.Calls.OrderBy(c => c));
        Assert.Contains("Claude Code: MCP (user scope): 2 added", vm.LogText);
        win.Close();
    }
}
