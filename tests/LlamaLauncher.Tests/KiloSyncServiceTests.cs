using System.Text.Json.Nodes;
using LlamaLauncher.Services;
using Xunit;

namespace LlamaLauncher.Tests;

/// <summary>
/// Unit tests for <see cref="KiloSyncService"/> with no Kilo CLI. Whether Kilo itself accepts the
/// result is tested separately in <see cref="KiloRealCliTests"/>.
/// </summary>
public class KiloSyncServiceTests
{
    private static KiloSyncService NoCli() => new(null);

    private static KiloSyncService.Result Sync(string path, string alias = "qwen", int context = 49152,
        string host = "0.0.0.0", int port = 8080, KiloFeatures? features = null, bool? vision = null,
        string name = "Qwen profile", KiloSyncService? svc = null)
        => (svc ?? NoCli()).Sync(path, alias, name, context, host, port, features, vision: vision);

    // ---- creating / updating the model entry ---------------------------------------

    [Fact]
    public void NewFile_CreatesProviderModelAndActiveModel()
    {
        using var t = new TempDir();
        var path = t.File("kilo.json");

        var r = Sync(path);

        Assert.True(r.Ok); Assert.True(r.Wrote);
        var root = Json.Read(path);
        Assert.Equal(KiloSyncService.SchemaUrl, Json.Str(root["$schema"]));
        var p = root["provider"]!["llama-local"]!;
        Assert.Equal("@ai-sdk/openai-compatible", Json.Str(p["npm"]));
        Assert.Equal("http://127.0.0.1:8080/v1", Json.Str(p["options"]!["baseURL"])); // 0.0.0.0 -> loopback
        var m = p["models"]!["qwen"]!;
        Assert.True(m["tool_call"]!.GetValue<bool>());
        Assert.Null(m["supportsToolCalls"]);        // OpenCode-only key; Kilo drops it
        Assert.Equal(49152, m["limit"]!["context"]!.GetValue<int>());
        Assert.Equal(12288, m["limit"]!["output"]!.GetValue<int>());
        Assert.Equal("llama-local/qwen", Json.Str(root["model"]));
        Assert.Equal("llama-local/qwen", Json.Str(root["small_model"]));
    }

    [Fact]
    public void ExistingFile_KeepsUnrelatedSettings_AndBacksUpOriginalOnce()
    {
        using var t = new TempDir();
        const string original = """
        {
          "$schema": "https://app.kilo.ai/config.json",
          "mcp": { "rea": { "type": "local", "command": ["node", "rea.mjs"], "enabled": true,
                            "environment": { "JAVA_HOME": "C:\\jdk" } } },
          "permission": { "bash": { "git *": "allow" } },
          "username": "tester"
        }
        """;
        var path = t.Write("kilo.json", original);

        Assert.True(Sync(path).Wrote);
        var root = Json.Read(path);
        Assert.Equal("node", Json.Str(root["mcp"]!["rea"]!["command"]![0]));
        Assert.Equal("C:\\jdk", Json.Str(root["mcp"]!["rea"]!["environment"]!["JAVA_HOME"]));
        Assert.Equal("allow", Json.Str(root["permission"]!["bash"]!["git *"]));
        Assert.Equal("tester", Json.Str(root["username"]));

        var bak = path + KiloSyncService.BackupSuffix;
        Assert.Equal(original, File.ReadAllText(bak));

        // A second, different change must not overwrite the original backup.
        Assert.True(Sync(path, context: 65536).Wrote);
        Assert.Equal(original, File.ReadAllText(bak));
        Assert.True(File.Exists(path + KiloSyncService.PrevSuffix));   // previous version kept
    }

    [Fact]
    public void SecondIdenticalSync_WritesNothing()
    {
        using var t = new TempDir();
        var path = t.File("kilo.json");
        Assert.True(Sync(path).Wrote);
        var before = File.ReadAllText(path);
        var stamp = File.GetLastWriteTimeUtc(path);

        var again = Sync(path);

        Assert.True(again.Ok); Assert.False(again.Wrote);
        Assert.Contains("already up to date", again.Message);
        Assert.Equal(before, File.ReadAllText(path));
        Assert.Equal(stamp, File.GetLastWriteTimeUtc(path));
    }

    [Fact]
    public void ExistingAlias_GetsNewContext_NameAndKeepsUserOutputLimit()
    {
        using var t = new TempDir();
        var path = t.Write("kilo.json", """
        { "provider": { "mine": { "options": { "baseURL": "http://127.0.0.1:8080/v1" },
            "models": { "qwen": { "name": "old", "limit": { "context": 1000, "output": 777 }, "tool_call": false } } } } }
        """);

        Sync(path, context: 32768, name: "New name");

        var m = Json.Read(path)["provider"]!["mine"]!["models"]!["qwen"]!;
        Assert.Equal(32768, m["limit"]!["context"]!.GetValue<int>());
        Assert.Equal(777, m["limit"]!["output"]!.GetValue<int>());       // user's value kept
        Assert.Equal("New name", Json.Str(m["name"]));
        Assert.False(m["tool_call"]!.GetValue<bool>());                  // user's choice kept
        Assert.Equal("mine/qwen", Json.Str(Json.Read(path)["model"]));
    }

    [Fact]
    public void LoneForeignProvider_IsNotReused_ALocalOneIsCreated()
    {
        using var t = new TempDir();
        var path = t.Write("kilo.json", """
        { "provider": { "cloud": { "options": { "baseURL": "https://api.example.com/v1", "apiKey": "k" },
                                   "models": { "big": { "limit": { "context": 1, "output": 1 } } } } } }
        """);

        Sync(path);

        var root = Json.Read(path);
        Assert.Null(root["provider"]!["cloud"]!["models"]!["qwen"]);               // not added to the cloud provider
        Assert.NotNull(root["provider"]!["llama-local"]!["models"]!["qwen"]);
        Assert.Equal("llama-local/qwen", Json.Str(root["model"]));
    }

    [Fact]
    public void ProviderAlreadyPointingAtThisServer_IsReused()
    {
        using var t = new TempDir();
        var path = t.Write("kilo.json", """
        { "provider": { "llamacpp": { "options": { "baseURL": "http://127.0.0.1:8080/v1" }, "models": {} } } }
        """);

        Sync(path);

        var root = Json.Read(path);
        Assert.NotNull(root["provider"]!["llamacpp"]!["models"]!["qwen"]);
        Assert.Null(root["provider"]!["llama-local"]);
    }

    [Fact]
    public void OwnProvider_FollowsPortChange_ForeignProviderIsOnlyWarnedAbout()
    {
        using var t = new TempDir();
        var path = t.File("kilo.json");
        Sync(path, port: 8080);
        var r = Sync(path, port: 9090);
        Assert.Contains("provider URL -> http://127.0.0.1:9090/v1", r.Message);
        Assert.Equal("http://127.0.0.1:9090/v1", Json.Str(Json.Read(path)["provider"]!["llama-local"]!["options"]!["baseURL"]));

        var foreign = t.Write("foreign.json", """
        { "provider": { "mine": { "options": { "baseURL": "http://10.0.0.5:1234/v1" },
            "models": { "qwen": { "limit": { "context": 1, "output": 1 } } } } } }
        """);
        var r2 = Sync(foreign, port: 8080);
        Assert.Contains("WARNING", r2.Message);
        Assert.Equal("http://10.0.0.5:1234/v1", Json.Str(Json.Read(foreign)["provider"]!["mine"]!["options"]!["baseURL"]));
    }

    [Fact]
    public void NewerProvidersLayout_IsRefused_AndFileIsUntouched()
    {
        using var t = new TempDir();
        const string text = """{ "providers": { "x": { "models": {} } } }""";
        var path = t.Write("kilo.json", text);

        var r = Sync(path);

        Assert.False(r.Ok);
        Assert.Contains("providers", r.Message);
        Assert.Equal(text, File.ReadAllText(path));
        Assert.False(File.Exists(path + KiloSyncService.BackupSuffix));
    }

    [Fact]
    public void Vision_OnAndOff()
    {
        using var t = new TempDir();
        var path = t.File("kilo.json");

        Sync(path, vision: true);
        var m = Json.Read(path)["provider"]!["llama-local"]!["models"]!["qwen"]!;
        Assert.True(m["attachment"]!.GetValue<bool>());
        Assert.Equal(["text", "image"], m["modalities"]!["input"]!.AsArray().Select(n => n!.GetValue<string>()).ToArray());

        Sync(path, vision: false);
        m = Json.Read(path)["provider"]!["llama-local"]!["models"]!["qwen"]!;
        Assert.False(m["attachment"]!.GetValue<bool>());
        Assert.DoesNotContain("image", m["modalities"]!["input"]!.AsArray().Select(n => n!.GetValue<string>()));
    }

    [Fact]
    public void SwitchActiveModelFalse_LeavesModelAlone()
    {
        using var t = new TempDir();
        var path = t.Write("kilo.json", """{ "model": "other/thing" }""");
        NoCli().Sync(path, "qwen", "n", 32768, "127.0.0.1", 8080, switchActiveModel: false);
        Assert.Equal("other/thing", Json.Str(Json.Read(path)["model"]));
        Assert.Null(Json.Read(path)["small_model"]);
    }

    // ---- bad input -------------------------------------------------------------------

    [Theory]
    [InlineData("[1,2,3]")]
    [InlineData("{ \"mcp\": ")]
    [InlineData("\"just a string\"")]
    public void UnusableFile_IsNotTouched(string text)
    {
        using var t = new TempDir();
        var path = t.Write("kilo.json", text);

        var r = Sync(path);

        Assert.False(r.Ok);
        Assert.Equal(text, File.ReadAllText(path));
        Assert.False(File.Exists(path + KiloSyncService.BackupSuffix));
    }

    [Fact]
    public void BadInputs_AreRejectedWithoutThrowing()
    {
        using var t = new TempDir();
        Assert.False(Sync("").Ok);
        Assert.False(Sync(t.File("k.json"), alias: "").Ok);
        Assert.False(Sync(t.File("k.json"), context: 0).Ok);
        Assert.False(File.Exists(t.File("k.json")));
    }

    [Fact]
    public void UnwritableTarget_ReportsErrorInsteadOfThrowing()
    {
        using var t = new TempDir();
        var dirAsFile = t.File("kilo.json");
        Directory.CreateDirectory(dirAsFile);     // a directory where the file should be
        var r = Sync(dirAsFile);
        Assert.False(r.Ok);
    }

    [Fact]
    public void Jsonc_CommentsAreReported_OriginalIsBackedUp()
    {
        using var t = new TempDir();
        const string text = "{\n  // my note\n  \"username\": \"v\", /* c */\n}\n";
        var path = t.Write("kilo.jsonc", text);

        var r = Sync(path);

        Assert.True(r.Ok);
        Assert.Contains("comments", r.Message);
        Assert.Equal(text, File.ReadAllText(path + KiloSyncService.BackupSuffix));
        Assert.Equal("v", Json.Str(Json.Read(path)["username"]));      // result is plain valid JSON
    }

    [Fact]
    public void Messages_NeverContainTheApiKey()
    {
        using var t = new TempDir();
        var path = t.Write("kilo.json", """
        { "provider": { "mine": { "options": { "baseURL": "http://127.0.0.1:8080/v1", "apiKey": "SECRET-ABC-123" },
          "models": {} } } }
        """);
        var r = Sync(path);
        Assert.DoesNotContain("SECRET-ABC-123", r.Message);
        // and the key itself is preserved in the file
        Assert.Equal("SECRET-ABC-123", Json.Str(Json.Read(path)["provider"]!["mine"]!["options"]!["apiKey"]));
    }

    [Fact]
    public void Writes_LeaveNoTempFilesBehind()
    {
        using var t = new TempDir();
        var path = t.File("kilo.json");
        Sync(path); Sync(path, context: 65536); Sync(path, context: 131072);
        Assert.DoesNotContain(Directory.GetFiles(t.Path), f => f.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase));
    }

    // ---- validation by Kilo ------------------------------------------------------------

    [Fact]
    public void WhenKiloRejectsTheConfig_NothingIsWritten()
    {
        using var t = new TempDir();
        const string text = """{ "username": "v" }""";
        var path = t.Write("kilo.json", text);
        var cli = new FakeKiloCli(valid: false, message: "Unrecognized key: bogus");

        var r = Sync(path, svc: new KiloSyncService(cli));

        Assert.False(r.Ok); Assert.False(r.Wrote);
        Assert.Contains("Unrecognized key: bogus", r.Message);
        Assert.Equal(text, File.ReadAllText(path));
        Assert.False(File.Exists(path + KiloSyncService.BackupSuffix));
        Assert.Equal(1, cli.Calls);
    }

    [Fact]
    public void WhenKiloAccepts_CandidateWasValidatedBeforeWriting()
    {
        using var t = new TempDir();
        var path = t.File("kilo.json");
        var cli = new FakeKiloCli(valid: true, message: "No config warnings.");

        var r = Sync(path, svc: new KiloSyncService(cli));

        Assert.True(r.Wrote);
        Assert.Contains("checked with kilo config check", r.Message);
        Assert.Equal(File.ReadAllText(path).Trim(), cli.LastJson!.Trim());   // validated exactly what was written
    }

    [Fact]
    public void SmallModelRejectedByNewerKilo_IsDroppedAndRetried()
    {
        using var t = new TempDir();
        var path = t.File("kilo.json");
        var cli = new SmallModelHostileCli();

        var r = Sync(path, svc: new KiloSyncService(cli));

        Assert.True(r.Ok); Assert.True(r.Wrote);
        Assert.Contains("small_model left out", r.Message);
        Assert.Null(Json.Read(path)["small_model"]);
        Assert.NotNull(Json.Read(path)["model"]);
        Assert.Equal(2, cli.Calls);
    }

    private sealed class SmallModelHostileCli() : KiloCli("x")
    {
        public int Calls;
        public override CheckResult CheckConfig(string json)
        {
            Calls++;
            return json.Contains("\"small_model\"")
                ? new CheckResult(true, false, "Unrecognized key: small_model")
                : new CheckResult(true, true, "No config warnings.");
        }
    }

    [Fact]
    public void WhenKiloCannotBeRun_ConfigIsStillWritten_AndSaysSo()
    {
        using var t = new TempDir();
        var path = t.File("kilo.json");
        var cli = new FakeKiloCli(valid: false, message: "Kilo CLI not found; config was not validated by Kilo.", ran: false);

        var r = Sync(path, svc: new KiloSyncService(cli));

        Assert.True(r.Wrote);
        Assert.Contains("not validated by Kilo", r.Message);
    }

    // ---- MCP -----------------------------------------------------------------------------

    private static readonly System.Collections.Generic.IReadOnlyList<LlamaLauncher.Models.McpServerDefinition> Catalog =
    [
        TestCatalog.Local("alpha", "alpha-bin", "alpha-bin", "--x"),
        TestCatalog.Remote("beta", "https://beta.example/mcp"),
        TestCatalog.Local("gamma", "gamma-bin", "gamma-bin"),
    ];

    [Fact]
    public void Mcp_AddsChecked_SkipsUncheckedAbsent_FlatLayout()
    {
        using var t = new TempDir();
        var path = t.File("kilo.json");

        var r = NoCli().ApplyFeatures(path, new KiloFeatures(Catalog, TestCatalog.Ids("alpha", "beta")));

        Assert.True(r.Wrote);
        var mcp = Json.Read(path)["mcp"]!;
        Assert.Equal("local", Json.Str(mcp["alpha"]!["type"]));
        Assert.Equal("alpha-bin", Json.Str(mcp["alpha"]!["command"]![0]));
        Assert.True(mcp["alpha"]!["enabled"]!.GetValue<bool>());
        Assert.Equal(60000, mcp["alpha"]!["timeout"]!.GetValue<int>());
        Assert.Equal("remote", Json.Str(mcp["beta"]!["type"]));
        Assert.Null(mcp["gamma"]);                    // unchecked and absent: not added
    }

    [Fact]
    public void Mcp_UncheckedExisting_IsDisabledNeverDeleted_AndForeignServersUntouched()
    {
        using var t = new TempDir();
        var path = t.Write("kilo.json", """
        { "mcp": {
            "alpha": { "type": "local", "command": ["alpha-bin"], "enabled": true, "timeout": 123 },
            "rea":   { "type": "local", "command": ["node", "rea.mjs"], "enabled": true } } }
        """);

        NoCli().ApplyFeatures(path, new KiloFeatures(Catalog, TestCatalog.Ids("beta")));

        var mcp = Json.Read(path)["mcp"]!;
        Assert.False(mcp["alpha"]!["enabled"]!.GetValue<bool>());
        Assert.Equal(123, mcp["alpha"]!["timeout"]!.GetValue<int>());     // user's setting kept
        Assert.True(mcp["rea"]!["enabled"]!.GetValue<bool>());            // not in catalog: untouched
        Assert.Equal("rea.mjs", Json.Str(mcp["rea"]!["command"]![1]));
    }

    [Fact]
    public void Mcp_EntryUnderAnotherKey_IsRecognisedBySignature_NotDuplicated()
    {
        using var t = new TempDir();
        var path = t.Write("kilo.json", """
        { "mcp": { "my-alpha": { "type": "local", "command": ["C:\\tools\\alpha-bin.exe", "--mine"], "enabled": false } } }
        """);

        NoCli().ApplyFeatures(path, new KiloFeatures(Catalog, TestCatalog.Ids("alpha")));

        var mcp = Json.Read(path)["mcp"]!.AsObject();
        Assert.Single(mcp);
        Assert.True(mcp["my-alpha"]!["enabled"]!.GetValue<bool>());
        Assert.Equal("--mine", Json.Str(mcp["my-alpha"]!["command"]![1]));
    }

    [Fact]
    public void Mcp_ServersLayout_UsesDisabledAndNoEnabledKey()
    {
        using var t = new TempDir();
        var path = t.Write("kilo.json", """
        { "mcp": { "servers": { "alpha": { "type": "local", "command": ["alpha-bin"] } } } }
        """);

        NoCli().ApplyFeatures(path, new KiloFeatures(Catalog, TestCatalog.Ids("beta")));

        var servers = Json.Read(path)["mcp"]!["servers"]!;
        Assert.True(servers["alpha"]!["disabled"]!.GetValue<bool>());
        Assert.Null(servers["alpha"]!["enabled"]);
        Assert.Null(servers["beta"]!["enabled"]);
        Assert.Null(servers["beta"]!["timeout"]);            // flat-only keys are not written here
        Assert.Null(servers["beta"]!["disabled"]);
    }

    [Fact]
    public void Mcp_EnvPlaceholderIsWrittenAsReference_NotResolved()
    {
        using var t = new TempDir();
        var path = t.File("kilo.json");
        var github = new LlamaLauncher.Models.McpServerDefinition
        {
            Id = "github", DisplayName = "g", Description = "g", Requirement = "-",
            Transport = LlamaLauncher.Models.McpTransport.Remote, Url = "https://api.githubcopilot.com/mcp/",
            Headers = new Dictionary<string, string> { ["Authorization"] = "Bearer {env:GITHUB_PERSONAL_ACCESS_TOKEN}" },
            DisableOAuth = true, Signature = "api.githubcopilot.com/mcp"
        };
        Environment.SetEnvironmentVariable("GITHUB_PERSONAL_ACCESS_TOKEN", "ghp_" + "SHOULDNOTAPPEAR000000000000000000");
        try
        {
            NoCli().ApplyFeatures(path, new KiloFeatures([github], TestCatalog.Ids("github")));
            var text = File.ReadAllText(path);
            Assert.Contains("{env:GITHUB_PERSONAL_ACCESS_TOKEN}", text);
            Assert.DoesNotContain("SHOULDNOTAPPEAR", text);
            Assert.False(Json.Read(path)["mcp"]!["github"]!["oauth"]!.GetValue<bool>());
        }
        finally { Environment.SetEnvironmentVariable("GITHUB_PERSONAL_ACCESS_TOKEN", null); }
    }

    // ---- permissions ---------------------------------------------------------------------

    private static JsonObject Perm(JsonObject root) => root["permission"]!.AsObject();

    [Fact]
    public void Yolo_On_AllowsEveryListedTool_AndOff_RemovesOnlyThatExactBlock()
    {
        var root = new JsonObject();
        KiloSyncService.ApplyPermissions(root, yolo: true, null);
        foreach (var key in KiloPermissions.YoloKeys)
            Assert.Equal("allow", Json.Str(Perm(root)[key]));

        KiloSyncService.ApplyPermissions(root, yolo: false, null);
        Assert.Null(root["permission"]);

        // A hand-written block survives YOLO being switched off.
        var mine = new JsonObject { ["permission"] = new JsonObject { ["bash"] = "ask" } };
        KiloSyncService.ApplyPermissions(mine, yolo: false, null);
        Assert.Equal("ask", Json.Str(Perm(mine)["bash"]));
    }

    [Fact]
    public void Yolo_On_ReportsWhenItReplacesAnExistingBlock()
    {
        var root = new JsonObject { ["permission"] = new JsonObject { ["bash"] = "deny" } };
        var note = KiloSyncService.ApplyPermissions(root, yolo: true, null);
        Assert.Contains("replaced", note);
        Assert.Equal("allow", Json.Str(Perm(root)["bash"]));
    }

    [Fact]
    public void Granular_SetsChosenTools_LeavesOthers_KeepsPatternRules()
    {
        var root = JsonNode.Parse("""{ "permission": { "read": "allow", "bash": { "git *": "allow" } } }""")!.AsObject();
        var note = KiloSyncService.ApplyPermissions(root, false, new Dictionary<string, string>
        {
            ["bash"] = "deny",          // user has pattern rules: must NOT be overwritten
            ["webfetch"] = "ask",
            ["edit"] = "deny",
            ["bogus-tool"] = "allow",   // unknown tool: ignored
            ["glob"] = "maybe",         // invalid action: ignored
        });

        var p = Perm(root);
        Assert.Equal("allow", Json.Str(p["read"]));                  // untouched
        Assert.Equal("allow", Json.Str(p["bash"]!["git *"]));        // pattern rules survive
        Assert.Equal("ask", Json.Str(p["webfetch"]));
        Assert.Equal("deny", Json.Str(p["edit"]));
        Assert.Null(p["bogus-tool"]); Assert.Null(p["glob"]);
        Assert.Contains("2 set", note);
        Assert.Contains("1 left as is", note);
    }

    [Fact]
    public void Granular_IsIgnoredWhileYoloIsOn()
    {
        var root = new JsonObject();
        KiloSyncService.ApplyPermissions(root, true, new Dictionary<string, string> { ["bash"] = "deny" });
        Assert.Equal("allow", Json.Str(Perm(root)["bash"]));
    }

    [Fact]
    public void Granular_WhenPermissionIsASingleValue_IsNotSplit()
    {
        var root = JsonNode.Parse("""{ "permission": "allow" }""")!.AsObject();
        var note = KiloSyncService.ApplyPermissions(root, false, new Dictionary<string, string> { ["bash"] = "deny" });
        Assert.Equal("allow", Json.Str(root["permission"]));
        Assert.Contains("single value", note);
    }

    [Fact]
    public void Granular_EmptySelection_DoesNotCreateAPermissionBlock()
    {
        var root = new JsonObject();
        KiloSyncService.ApplyPermissions(root, false, new Dictionary<string, string>());
        Assert.Null(root["permission"]);
    }

    // ---- default path ------------------------------------------------------------------

    [Collection("env")]
    public class DefaultPath : IDisposable
    {
        private readonly string? _kilo = Environment.GetEnvironmentVariable("KILO_CONFIG_DIR");
        private readonly string? _xdg = Environment.GetEnvironmentVariable("XDG_CONFIG_HOME");

        // The machine's saved KILO_CONFIG_DIR (registry) must not leak into these tests.
        public DefaultPath() => KiloSyncService.UserEnvironmentOverride = _ => null;

        public void Dispose()
        {
            KiloSyncService.UserEnvironmentOverride = null;
            Environment.SetEnvironmentVariable("KILO_CONFIG_DIR", _kilo);
            Environment.SetEnvironmentVariable("XDG_CONFIG_HOME", _xdg);
        }

        [Fact]
        public void KiloConfigDir_Wins_AndPrefersExistingKiloJson()
        {
            using var t = new TempDir();
            Environment.SetEnvironmentVariable("KILO_CONFIG_DIR", t.Path);
            Assert.Equal(t.File("kilo.json"), KiloSyncService.DefaultConfigPath());      // new file -> kilo.json

            t.Write("kilo.jsonc", "{}");
            Assert.Equal(t.File("kilo.jsonc"), KiloSyncService.DefaultConfigPath());     // only .jsonc exists

            t.Write("kilo.json", "{}");
            Assert.Equal(t.File("kilo.json"), KiloSyncService.DefaultConfigPath());      // loads after .jsonc here
        }

        [Fact]
        public void GlobalDir_PicksTheFileKiloLoadsLast()
        {
            using var t = new TempDir();
            Environment.SetEnvironmentVariable("KILO_CONFIG_DIR", null);
            Environment.SetEnvironmentVariable("XDG_CONFIG_HOME", t.Path);
            var dir = Path.Combine(t.Path, "kilo");

            t.Write(Path.Combine("kilo", "kilo.json"), "{}");
            Assert.Equal(Path.Combine(dir, "kilo.json"), KiloSyncService.DefaultConfigPath());

            // In the global folder kilo.jsonc loads after kilo.json, so its values win.
            t.Write(Path.Combine("kilo", "kilo.jsonc"), "{}");
            Assert.Equal(Path.Combine(dir, "kilo.jsonc"), KiloSyncService.DefaultConfigPath());

            t.Write(Path.Combine("kilo", "opencode.jsonc"), "{}");
            Assert.Equal(Path.Combine(dir, "opencode.jsonc"), KiloSyncService.DefaultConfigPath());
        }

        [Fact]
        public void GlobalKiloJson_ShadowedByKiloJsonc_IsReportedWithTheKeys()
        {
            using var t = new TempDir();
            Environment.SetEnvironmentVariable("KILO_CONFIG_DIR", null);
            var json = t.Write("kilo.json", "{}");
            t.Write("kilo.jsonc", """
            // written by Kilo
            { "model": "kilo/some-cloud-model", "mcp": { "x": { "type": "local", "command": ["x"] } }, "theme": "dark", }
            """);

            var r = new KiloSyncService(null, _ => true, _ => true).Sync(json, "qwen", "n", 32768, "127.0.0.1", 8080);

            Assert.True(r.Ok, r.Message);
            Assert.Contains("WARNING: Kilo loads", r.Message);
            Assert.Contains("kilo.jsonc (model, mcp)", r.Message);
            Assert.DoesNotContain("theme", r.Message);
            Assert.Empty(KiloSyncService.ShadowingFiles(t.File("kilo.jsonc")));     // nothing loads after it here
        }

        [Fact]
        public void WithoutKiloConfigDir_UsesXdgThenHomeDotConfig()
        {
            using var t = new TempDir();
            Environment.SetEnvironmentVariable("KILO_CONFIG_DIR", null);
            Environment.SetEnvironmentVariable("XDG_CONFIG_HOME", t.Path);
            // A new global file is kilo.jsonc, the name Kilo creates there itself.
            Assert.Equal(Path.Combine(t.Path, "kilo", "kilo.jsonc"), KiloSyncService.DefaultConfigPath());

            Environment.SetEnvironmentVariable("XDG_CONFIG_HOME", null);
            var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            Assert.StartsWith(Path.Combine(home, ".config", "kilo"), KiloSyncService.DefaultConfigPath());
        }
    }
}

[CollectionDefinition("env", DisableParallelization = true)]
public class EnvCollection;
