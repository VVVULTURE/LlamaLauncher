using System.Text.Json.Nodes;
using LlamaLauncher.Models;
using LlamaLauncher.Services;
using Xunit;

namespace LlamaLauncher.Tests;

/// <summary>
/// Fixes for the confirmed findings of the local-model review of v3.1: a bypassPermissions mode
/// of the user's own, no-op agent syncs, MCP server matching, secrets in the preset comment,
/// free-text option values, infinite tensor splits, the launcher's execute-bit check and
/// reported backup failures.
/// </summary>
public class LocalReviewFixTests
{
    private static readonly ClaudeCodeSyncService Claude = new();

    private static bool IsBypass(string path)
        => Json.Read(path)["permissions"]?["defaultMode"]?.GetValue<string>() == "bypassPermissions";

    private static ClaudeCodeSyncService.Result SyncClaude(string path, bool yolo)
        => Claude.Sync(path, "qwen", 131072, "127.0.0.1", 8080, yolo);

    // ---- Claude Code: a bypassPermissions mode the user set is theirs -----------------------

    [Fact]
    public void ClaudeSync_YoloOff_KeepsUsersOwnBypassMode()
    {
        using var t = new TempDir();
        var path = t.Write("settings.json",
            """{ "permissions": { "defaultMode": "bypassPermissions" }, "skipDangerousModePermissionPrompt": true }""");

        var first = SyncClaude(path, yolo: false);
        Assert.True(first.Changed, first.Message);
        Assert.True(IsBypass(path));
        Assert.Contains("left on", first.Message);

        // Later loads read the pristine backup to tell it is the user's.
        SyncClaude(path, yolo: false);
        Assert.True(IsBypass(path));
    }

    [Fact]
    public void ClaudeSync_YoloRoundTrip_And_Restore_KeepUsersOwnBypassMode()
    {
        using var t = new TempDir();
        var path = t.Write("settings.json", """{ "permissions": { "defaultMode": "bypassPermissions" } }""");

        SyncClaude(path, yolo: true);
        SyncClaude(path, yolo: false);
        Assert.True(IsBypass(path));

        Claude.Restore(path);
        Assert.True(IsBypass(path));
    }

    [Fact]
    public void ClaudeSync_YoloOff_StillRemovesBypassLlamaLauncherSet()
    {
        using var t = new TempDir();
        var created = t.File("new.json");
        SyncClaude(created, yolo: true);
        Assert.True(IsBypass(created));
        SyncClaude(created, yolo: false);
        Assert.False(IsBypass(created));

        // Set by a version from before the stash: not in the pristine copy, so it is LlamaLauncher's.
        var old = t.Write("old.json",
            """{ "theme": "dark", "permissions": { "defaultMode": "bypassPermissions" }, "skipDangerousModePermissionPrompt": true }""");
        t.Write("old.json" + AgentConfigFile.PristineSuffix, """{ "theme": "dark" }""");
        SyncClaude(old, yolo: false);
        Assert.False(IsBypass(old));
        Assert.Null(Json.Read(old)["skipDangerousModePermissionPrompt"]);
    }

    [Fact]
    public void ClaudeSync_NothingChanged_DoesNotRewriteTheFile()
    {
        using var t = new TempDir();
        var path = t.File("settings.json");
        Assert.True(SyncClaude(path, yolo: false).Wrote);

        var before = File.GetLastWriteTimeUtc(path);
        File.Delete(path + AgentConfigFile.PreviousSuffix);
        var again = SyncClaude(path, yolo: false);

        Assert.True(again.Changed, again.Message);
        Assert.False(again.Wrote);
        Assert.False(File.Exists(path + AgentConfigFile.PreviousSuffix)); // no backup churn
        Assert.Equal(before, File.GetLastWriteTimeUtc(path));

        Assert.True(Claude.Sync(path, "qwen", 65536, "127.0.0.1", 8080, false).Wrote);
    }

    // ---- OpenCode: no-op sync ---------------------------------------------------------------

    [Fact]
    public void OpenCodeSync_NothingChanged_KeepsFileAndComments()
    {
        using var t = new TempDir();
        var path = t.File("opencode.json");
        var oc = new OpenCodeSyncService();
        var features = new OpenCodeFeatures(McpCatalog.All, TestCatalog.Ids("roslyn"), EnableLsp: true);

        Assert.True(oc.Sync(path, "qwen", "Qwen", 65536, "127.0.0.1", 8080, features).Wrote);
        var text = File.ReadAllText(path);
        File.WriteAllText(path, text.Insert(text.IndexOf('{') + 1, "\n  // mine\n"));

        var again = oc.Sync(path, "qwen", "Qwen", 65536, "127.0.0.1", 8080, features);
        Assert.True(again.Changed, again.Message);
        Assert.False(again.Wrote);
        Assert.Contains("// mine", File.ReadAllText(path));

        Assert.True(oc.ApplyFeatures(path, features with { EnableLsp = false }).Wrote);
    }

    // ---- MCP server matching --------------------------------------------------------------

    private static McpServerDefinition Catalog(string id) => McpCatalog.All.First(d => d.Id == id);

    private static string? Find(string json, string id)
        => OpenCodeSyncService.FindExisting(JsonNode.Parse(json)!.AsObject(), Catalog(id));

    [Fact]
    public void FindExisting_DoesNotTakeOverServersThatOnlyContainTheName()
    {
        Assert.Null(Find("""{ "mine": { "type": "remote", "url": "https://internal.roslyn-tools.example.com/mcp" } }""", "roslyn"));
        Assert.Null(Find("""{ "mine": { "type": "local", "command": ["/src/roslyn-analyzers/run.sh"] } }""", "roslyn"));
        Assert.Null(Find("""{ "mine": { "type": "local", "command": ["my-server-memory-tool"] } }""", "memory"));
        Assert.Null(Find("""{ "mine": { "type": "remote", "url": "https://example.com/?next=mcp.context7.com" } }""", "context7"));
    }

    [Fact]
    public void FindExisting_StillRecognisesTheServerUnderAnotherKey()
    {
        Assert.Equal("r", Find("""{ "r": { "type": "local", "command": ["C:\\tools\\roslyn-mcp.exe"] } }""", "roslyn"));
        Assert.Equal("r", Find("""{ "r": { "type": "local", "command": ["dnx", "RoslynMcpServer", "--yes"] } }""", "roslyn"));
        Assert.Equal("p", Find("""{ "p": { "type": "local", "command": ["npx", "-y", "@playwright/mcp@0.0.40"] } }""", "playwright"));
        Assert.Equal("m", Find("""{ "m": { "type": "local", "command": ["npx", "-y", "@modelcontextprotocol/server-memory"] } }""", "memory"));
        Assert.Equal("c", Find("""{ "c": { "type": "local", "command": ["npx", "mcp-remote", "https://mcp.context7.com/mcp"] } }""", "context7"));
        Assert.Equal("l", Find("""{ "l": { "type": "remote", "url": "https://learn.microsoft.com/api/mcp/" } }""", "microsoft-learn"));
        Assert.Equal("g", Find("""{ "g": { "type": "remote", "url": "https://api.githubcopilot.com/mcp/readonly" } }""", "github"));
    }

    // ---- Preset INI -----------------------------------------------------------------------

    [Fact]
    public void Preset_MasksSecretsInTheComment_KeepsValuesThatStartWithADash()
    {
        using var t = new TempDir();
        var serverDir = System.IO.Path.Combine(t.Path, "srv");
        Directory.CreateDirectory(serverDir);
        var config = new AppConfig { ModelsFolder = t.Path, LlamaServerPath = System.IO.Path.Combine(serverDir, "llama-server") };
        config.Models["p"] = new ModelConfig
        {
            ProfileName = "p", FileName = "m.gguf", Alias = "m", ContextSize = 4096, IsConfigured = true,
            ExtraArgs = "--api-key -abcSECRET --hf-token hf_ABCDEFGHIJKLMNOPQRSTUVWX --mmproj rel/missing.gguf --seed -1"
        };

        var ini = new PresetIniService().Build(config);

        var comment = ini.Split('\n').Single(l => l.StartsWith("; extra args:", StringComparison.Ordinal));
        Assert.DoesNotContain("SECRET", comment);
        Assert.DoesNotContain("hf_ABC", comment);
        Assert.Contains("api-key = -abcSECRET", ini);      // llama-server reads the real value
        Assert.DoesNotContain("abcSECRET = 1", ini);
        Assert.Contains("seed = -1", ini);
        Assert.DoesNotContain("mmproj = rel/missing.gguf", ini); // dropped, as the launcher does
    }

    // ---- Smaller items --------------------------------------------------------------------

    [Theory]
    [InlineData("3,Infinity")]
    [InlineData("1e400,1")]
    [InlineData("-Infinity,1")]
    public void TensorSplit_RejectsInfiniteValues(string text)
    {
        Assert.Null(GpuPlanner.ParseSplit(text));
        Assert.Null(GpuPlanner.FormatSplit(text));
    }

    [Fact]
    public void Launcher_RefusesANonExecutableServer_BeforeStoppingAnything()
    {
        if (OperatingSystem.IsWindows()) return; // no execute bit
        using var t = new TempDir();
        var exe = t.Write("llama-server", "#!/bin/sh\n");
        t.Write("m.gguf", "x");
        File.SetUnixFileMode(exe, UnixFileMode.UserRead | UnixFileMode.UserWrite);

        var ex = Assert.Throws<InvalidOperationException>(
            () => new LlamaServerLauncher().Start(exe, new ModelConfig { FileName = "m.gguf" }, t.Path));
        Assert.Contains("chmod +x", ex.Message);
        Assert.Contains("left as is", ex.Message);

        File.SetUnixFileMode(exe, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        Assert.Null(LlamaServerLauncher.NotExecutableReason(exe));
    }

    [Fact]
    public void AtomicWrite_ReportsAFailedBackup_AndStillWrites()
    {
        using var t = new TempDir();
        var path = t.Write("a.json", "{}");
        Directory.CreateDirectory(path + ".prev"); // the backup can't be written over a folder

        AtomicFile.WriteAllText(path, "{\"x\":1}", path + ".prev", out var backupError);

        Assert.NotNull(backupError);
        Assert.Contains("\"x\"", File.ReadAllText(path));
    }
}
