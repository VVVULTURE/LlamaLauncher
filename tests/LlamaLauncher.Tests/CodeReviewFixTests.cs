using System.Text;
using LlamaLauncher.Models;
using LlamaLauncher.Services;
using LlamaLauncher.ViewModels;
using Xunit;

namespace LlamaLauncher.Tests;

/// <summary>
/// Fixes from the December 2026 code review: Claude Code GitHub-auth detection, secrets in the
/// launch log, the launch command line, crash-safe copies, and smaller items. Also the first
/// direct tests of <see cref="LlamaServerLauncher.BuildArguments"/>, QuoteArg and ExtraArgs.
/// </summary>
public class CodeReviewFixTests
{
    // ---- Claude Code: headers as stored, not as `claude mcp get` prints them ----------------

    [Fact]
    public void ClaudeStoredHeaders_AreTheReference_NotTheResolvedToken()
    {
        using var t = new TempDir();
        // What Claude Code 2.1.98 writes for `claude mcp add-json --scope user github ...`.
        var file = t.Write(".claude.json", """
            { "numStartups": 3,
              "mcpServers": { "github": { "type": "http", "url": "https://api.githubcopilot.com/mcp/",
                "headers": { "Authorization": "Bearer ${GITHUB_PERSONAL_ACCESS_TOKEN}", "X-MCP-Readonly": "true" } } } }
            """);

        var headers = ClaudeCli.ReadStoredUserHeaders(file, "github");

        Assert.NotNull(headers);
        Assert.Equal(GitHubMcp.ClaudeBearerReference, headers!["authorization"]);   // any case
        Assert.Equal("true", headers[GitHubMcp.ReadOnlyHeader]);
        Assert.Null(ClaudeCli.ReadStoredUserHeaders(file, "other"));
        Assert.Null(ClaudeCli.ReadStoredUserHeaders(t.File("missing.json"), "github"));
        Assert.Null(ClaudeCli.ReadStoredUserHeaders(t.Write("bad.json", "{ not json"), "github"));
    }

    [Fact]
    public void ClaudeUserConfigFile_FollowsClaudeConfigDir()
    {
        using var t = new TempDir();
        var cli = new ClaudeCli(null, new Dictionary<string, string> { ["CLAUDE_CONFIG_DIR"] = t.Path });
        Assert.Equal(Path.Combine(t.Path, ".claude.json"), cli.UserConfigFile());
    }

    // ---- Secrets in the launch log -----------------------------------------------------------

    [Theory]
    [InlineData("llama-server -m a.gguf --api-key sk-local-123 --port 8080", "--api-key <hidden> --port 8080")]
    [InlineData("llama-server --api-key=hunter2 -c 4096", "--api-key=<hidden> -c 4096")]
    [InlineData("llama-server --hf-token hf_abcdefghijklmnopqrstu -hf org/model", "--hf-token <hidden> -hf org/model")]
    [InlineData("llama-server -hft \"my token\" --jinja", "-hft <hidden> --jinja")]
    [InlineData("llama-server --mmproj-url https://user:p4ss@host/m.gguf", "--mmproj-url https://<hidden>@host/m.gguf")]
    public void LaunchCommandLine_HidesSecrets(string line, string expectedTail)
    {
        var masked = SecretMask.MaskCommandLine(line);
        Assert.EndsWith(expectedTail, masked);
        Assert.DoesNotContain("sk-local-123", masked);
        Assert.DoesNotContain("hunter2", masked);
        Assert.DoesNotContain("p4ss", masked);
    }

    [Fact]
    public void LaunchCommandLine_KeepsPathsAndReferences()
    {
        const string line = "llama-server --api-key-file C:\\keys\\k.txt --ssl-key-file key.pem -c 4096";
        Assert.Equal(line, SecretMask.MaskCommandLine(line));
        Assert.Equal("Authorization: Bearer ${GITHUB_PERSONAL_ACCESS_TOKEN}",
                     SecretMask.Mask("Authorization: Bearer ${GITHUB_PERSONAL_ACCESS_TOKEN}"));
    }

    [Fact]
    public void Mask_HidesAQuotedValueWhole_EvenWithCommasOrBraces()
    {
        var masked = SecretMask.Mask("""{"password": "ab,cd}ef", "user": "j"}""");
        Assert.Equal("""{"password": "<hidden>", "user": "j"}""", masked);
    }

    // ---- The launch command line ------------------------------------------------------------

    private static readonly ServerCapabilities Modern = new(HasLoadMode: true, HasMmapPlusMlock: true);

    [Fact]
    public void BuildArguments_HasTheCoreFlags_AndQuotesPathsWithSpaces()
    {
        var cfg = new ModelConfig
        {
            FileName = "Qwen3 27B.gguf", GpuLayers = 99, ContextSize = 65536, Port = 8081, Host = "0.0.0.0",
            Alias = "qwen local", CacheTypeK = "q8_0", CacheTypeV = "q8_0", FlashAttention = true, Jinja = true,
            ChatTemplateKwargs = """{"reasoning_effort":"high"}"""
        };

        var args = new LlamaServerLauncher().BuildArguments(cfg, "C:\\My Models", Modern);
        var tokens = ExtraArgs.Tokenize(args);

        Assert.Equal(Path.Combine("C:\\My Models", "Qwen3 27B.gguf"), After(tokens, "--model"));
        Assert.Equal("99", After(tokens, "-ngl"));
        Assert.Equal("65536", After(tokens, "-c"));
        Assert.Equal("8081", After(tokens, "--port"));
        Assert.Equal("0.0.0.0", After(tokens, "--host"));
        Assert.Equal("qwen local", After(tokens, "--alias"));
        Assert.Equal("q8_0", After(tokens, "--cache-type-k"));
        Assert.Equal("""{"reasoning_effort":"high"}""", After(tokens, "--chat-template-kwargs"));
        Assert.Contains("--jinja", tokens);
    }

    [Fact]
    public void BuildArguments_UsesLoadModeOnNewBuilds_AndOldFlagsOnOldOnes()
    {
        var cfg = new ModelConfig { FileName = "m.gguf", NoMmap = true, Mlock = true };
        var launcher = new LlamaServerLauncher();

        var modern = ExtraArgs.Tokenize(launcher.BuildArguments(cfg, "/models", Modern));
        var legacy = ExtraArgs.Tokenize(launcher.BuildArguments(cfg, "/models", ServerCapabilities.Legacy));

        Assert.Contains("--load-mode", modern);
        Assert.DoesNotContain("--no-mmap", modern);
        Assert.Contains("--no-mmap", legacy);
        Assert.Contains("--mlock", legacy);
    }

    [Theory]
    [InlineData("plain")]
    [InlineData("with space")]
    [InlineData("""{"a":"b c"}""")]
    [InlineData("C:\\path with space\\")]
    [InlineData("ends\\with\\\"quote")]
    [InlineData("")]
    public void QuoteArg_RoundTripsThroughTokenize(string value)
        => Assert.Equal(new[] { value }, ExtraArgs.Tokenize(LlamaServerLauncher.QuoteArg(value)).ToArray());

    [Fact]
    public void ExtraArgs_ModelsToken_IsQuotedWhenTheFolderHasSpaces()
    {
        using var t = new TempDir();
        var folder = Path.Combine(t.Path, "My Models");
        Directory.CreateDirectory(folder);
        File.WriteAllText(Path.Combine(folder, "mmproj.gguf"), "x");

        var expanded = ExtraArgs.Expand("--mmproj {models}/mmproj.gguf --no-mmproj-offload", folder, out var note);

        Assert.Null(note);
        var tokens = ExtraArgs.Tokenize(expanded);
        Assert.Equal(folder + "/mmproj.gguf", After(tokens, "--mmproj"));
        Assert.True(ExtraArgs.HasVision("--mmproj {models}/mmproj.gguf", folder));
    }

    [Fact]
    public void ExtraArgs_MissingProjector_IsDroppedWithItsOffloadFlag()
    {
        using var t = new TempDir();
        var expanded = ExtraArgs.Expand("--mmproj {models}/nope.gguf --no-mmproj-offload -t 8", t.Path, out var note);

        Assert.Equal("-t 8", expanded);
        Assert.Contains("Vision file not found", note);
        Assert.False(ExtraArgs.HasVision("--mmproj {models}/nope.gguf", t.Path));
    }

    [Fact]
    public void ExtraArgs_RelativeProjector_IsCheckedAgainstTheServerFolder()
    {
        using var t = new TempDir();
        File.WriteAllText(t.File("here.gguf"), "x");

        var kept = ExtraArgs.Expand("--mmproj here.gguf", "/models", t.Path, out var keptNote);
        var dropped = ExtraArgs.Expand("--mmproj missing.gguf -t 8", "/models", t.Path, out var droppedNote);
        var unchecked_ = ExtraArgs.Expand("--mmproj missing.gguf", "/models", out var uncheckedNote);

        Assert.Equal("--mmproj here.gguf", kept);
        Assert.Null(keptNote);
        Assert.Equal("-t 8", dropped);
        Assert.NotNull(droppedNote);
        Assert.Equal("--mmproj missing.gguf", unchecked_);   // folder unknown (the INI preset): left to llama-server
        Assert.Null(uncheckedNote);
    }

    // ---- Crash-safe copies ---------------------------------------------------------------------

    [Fact]
    public void AtomicCopy_WritesTheWholeFile_AndRespectsOverwrite()
    {
        using var t = new TempDir();
        var src = t.Write("a.json", new string('x', 100_000));
        var dst = t.File("sub/a.json.bak");

        AtomicFile.Copy(src, dst, overwrite: false);
        Assert.Equal(File.ReadAllText(src), File.ReadAllText(dst));
        Assert.Throws<IOException>(() => AtomicFile.Copy(src, dst, overwrite: false));

        File.WriteAllText(src, "new");
        AtomicFile.Copy(src, dst, overwrite: true);
        Assert.Equal("new", File.ReadAllText(dst));
        Assert.Empty(Directory.GetFiles(Path.GetDirectoryName(dst)!, "*.tmp"));
    }

    // ---- Config: dropped profiles are kept on disk -----------------------------------------------

    [Fact]
    public void Config_DroppingAProfile_KeepsTheFileAsItWas_Once()
    {
        using var t = new TempDir();
        var path = t.Write("llama-models.json", """{ "Models": { "ok": { "FileName": "a.gguf" }, "broken": { "FileName": "" } } }""");

        var svc = new ConfigService(path);
        var cfg = svc.Load();
        Assert.Single(cfg.Models);
        Assert.Contains("kept as", svc.LoadWarning);

        new ConfigService(path).Load();                               // same file again: no second copy
        var copies = Directory.GetFiles(t.Path, "llama-models.before-repair-*.json");
        Assert.Single(copies);
        Assert.Contains("broken", File.ReadAllText(copies[0]));
    }

    // ---- Run history: what changes GPU memory ------------------------------------------------------

    [Fact]
    public void Signature_ChangesWithFlashAttentionAndKvSplit_ButNotWithThreads()
    {
        var baseCfg = new ModelConfig { FileName = "m.gguf" };
        var sig = RunHistoryService.SignatureFor(baseCfg);

        Assert.NotEqual(sig, RunHistoryService.SignatureFor(new ModelConfig { FileName = "m.gguf", FlashAttention = false }));
        Assert.NotEqual(sig, RunHistoryService.SignatureFor(new ModelConfig { FileName = "m.gguf", KvUnified = false }));
        Assert.Equal(sig, RunHistoryService.SignatureFor(new ModelConfig { FileName = "m.gguf", Threads = 12, Perf = true }));
    }

    // ---- GPU plan notes ------------------------------------------------------------------------------

    [Fact]
    public void GpuPlan_ExplainsAMainGpuItDoesntUse_AndAnUnknownSplitMode()
    {
        var rig = new[] { new RigGpu(0, "A", 16), new RigGpu(1, "B", 16), new RigGpu(2, "C", 16) };

        var plan = GpuPlanner.Plan(rig, new ModelConfig { GpuDevices = "0,1", MainGpu = 2, SplitMode = "rows" });

        Assert.Equal(GpuPlanner.ModeLayer, plan.Mode);
        Assert.Contains("Main GPU 2", plan.SplitNote);
        Assert.Contains("\"rows\"", plan.SplitNote);
        Assert.Contains("Main GPU 2", plan.Describe());
        Assert.Null(GpuPlanner.Plan(rig, new ModelConfig { GpuDevices = "0,1", MainGpu = 1, SplitMode = "row" }).SplitNote);
    }

    // ---- Model list: a real model with "mmproj" in its name ----------------------------------------

    [Fact]
    public void Scanner_HidesProjectors_ButKeepsARealModelNamedMmproj()
    {
        using var t = new TempDir();
        File.WriteAllBytes(t.File("model.gguf"), MinimalGguf("llama"));
        File.WriteAllBytes(t.File("mmproj-model-f16.gguf"), MinimalGguf("clip", blocks: 0));
        File.WriteAllBytes(t.File("mmproj-finetune.gguf"), MinimalGguf("llama"));

        var list = new ModelScanner().Scan(t.Path);

        Assert.Equal(new[] { "mmproj-finetune.gguf", "model.gguf" }, list.ToArray());
    }

    /// <summary>A GGUF header with general.architecture and &lt;arch&gt;.block_count and no tensors.</summary>
    private static byte[] MinimalGguf(string arch, uint blocks = 4)
    {
        using var ms = new MemoryStream();
        using var w = new BinaryWriter(ms, Encoding.UTF8);
        void Str(string s) { var b = Encoding.UTF8.GetBytes(s); w.Write((ulong)b.Length); w.Write(b); }
        w.Write(0x46554747u);   // "GGUF"
        w.Write(3u);            // version
        w.Write(0ul);           // tensors
        w.Write(blocks > 0 ? 2ul : 1ul);
        Str("general.architecture"); w.Write(8u); Str(arch);
        if (blocks > 0) { Str(arch + ".block_count"); w.Write(4u); w.Write(blocks); }
        w.Flush();
        return ms.ToArray();
    }

    // ---- Smaller items -----------------------------------------------------------------------------

    [Fact]
    public void Editor_ClampsPortAndContext()
    {
        var editor = new ModelConfigViewModel(new ModelConfig { FileName = "m.gguf" })
        {
            Port = 70000,
            ContextSize = -5
        };
        Assert.Equal(65535, editor.Port);
        Assert.Equal(0, editor.ContextSize);
        editor.Port = 0;
        Assert.Equal(1, editor.Port);
    }

    [Fact]
    public void PresetHeader_SaysWhenProfilesUseDifferentAddresses()
    {
        var config = new AppConfig { ModelsFolder = "/models" };
        config.Models["a"] = new ModelConfig { ProfileName = "a", FileName = "a.gguf", IsConfigured = true, Port = 8080 };
        config.Models["b"] = new ModelConfig { ProfileName = "b", FileName = "b.gguf", IsConfigured = true, Port = 8081 };

        var ini = new PresetIniService().Build(config);

        Assert.Contains("2 different addresses", ini);
        Assert.DoesNotContain("different addresses",
            new PresetIniService().Build(new AppConfig { Models = { ["a"] = config.Models["a"] } }));
    }

    [Fact]
    public void SelfUpgrade_ChecksTheFolderIsWritable()
    {
        using var t = new TempDir();
        Assert.True(UpdateService.CanWriteTo(t.Path));
        Assert.False(UpdateService.CanWriteTo(Path.Combine(t.Path, "does-not-exist")));
        Assert.Empty(Directory.GetFiles(t.Path));
    }

    [Fact]
    public void CommandLocator_ExpandsTheHomeFolder()
    {
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        Assert.Equal(home + "/bin/tool", CommandLocator.ExpandHome("~/bin/tool"));
        Assert.Equal("~other/x", CommandLocator.ExpandHome("~other/x"));
        Assert.Equal("plain", CommandLocator.ExpandHome("plain"));
    }

    private static string After(IReadOnlyList<string> tokens, string flag)
    {
        var i = tokens.ToList().IndexOf(flag);
        Assert.True(i >= 0 && i + 1 < tokens.Count, $"{flag} not found in: {string.Join(" ", tokens)}");
        return tokens[i + 1];
    }
}
