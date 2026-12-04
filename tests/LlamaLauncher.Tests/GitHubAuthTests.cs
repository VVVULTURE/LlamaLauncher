using System.Diagnostics;
using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using LlamaLauncher.Services;
using Xunit;
using Xunit.Abstractions;

namespace LlamaLauncher.Tests;

// ---- test doubles -------------------------------------------------------------------------

public sealed class FakeUserEnvironment(bool canPersist = true, string? failWith = null) : IUserEnvironment
{
    public Dictionary<string, string> Values { get; } = new();
    public bool CanPersist => canPersist;
    public string? Get(string name) => Values.TryGetValue(name, out var v) ? v : null;

    public string? Set(string name, string? value)
    {
        if (failWith is not null) return failWith;
        if (value is null) Values.Remove(name); else Values[name] = value;
        return null;
    }
}

/// <summary>Stands in for api.github.com: answers GET /user from a script and records what it was sent.</summary>
public sealed class FakeGitHubApi : IDisposable
{
    private readonly HttpListener _listener = new();
    public int Port { get; }
    public List<string?> AuthHeaders { get; } = [];
    public string Url => $"http://127.0.0.1:{Port}";

    public FakeGitHubApi(Func<string?, (int Status, string Body, string? Scopes)> script)
    {
        var l = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0);
        l.Start(); Port = ((IPEndPoint)l.LocalEndpoint).Port; l.Stop();
        _listener.Prefixes.Add(Url + "/");
        _listener.Start();
        _ = Task.Run(async () =>
        {
            while (true)
            {
                HttpListenerContext ctx;
                try { ctx = await _listener.GetContextAsync(); } catch { return; }
                var auth = ctx.Request.Headers["Authorization"];
                lock (AuthHeaders) AuthHeaders.Add(auth);
                var (status, body, scopes) = script(auth);
                ctx.Response.StatusCode = status;
                if (scopes is not null) ctx.Response.Headers["X-OAuth-Scopes"] = scopes;
                var bytes = Encoding.UTF8.GetBytes(body);
                ctx.Response.ContentType = "application/json";
                ctx.Response.OutputStream.Write(bytes);
                ctx.Response.Close();
            }
        });
    }

    public void Dispose() { try { _listener.Stop(); _listener.Close(); } catch { } }
}

/// <summary>An in-memory Claude Code: remembers MCP servers instead of running the real CLI.</summary>
public sealed class FakeClaudeCli(bool installed = true) : ClaudeCli(installed ? typeof(FakeClaudeCli).Assembly.Location : "does-not-exist")
{
    public Dictionary<string, McpEntry> Servers { get; } = new();
    public List<string> Calls { get; } = [];

    public override McpEntry GetMcp(string name)
        => Servers.TryGetValue(name, out var e) ? e : new McpEntry(false, "", "", "", "");

    public override Outcome AddHttpMcp(string name, string url, IReadOnlyDictionary<string, string> headers)
    {
        Calls.Add("add " + name);
        Servers[name] = new McpEntry(true, "User config (available in all your projects)", "http", url, headers["Authorization"],
                                     headers.TryGetValue(GitHubMcp.ReadOnlyHeader, out var ro) ? ro : "");
        return new Outcome(true, "added to Claude Code (user scope)");
    }

    public override Outcome RemoveMcp(string name)
    {
        Calls.Add("remove " + name);
        Servers.Remove(name);
        return new Outcome(true, "removed from Claude Code (user scope)");
    }
}

/// <summary>Runs fixtures/fake-http-mcp.mjs, which records the Authorization header it receives.</summary>
public sealed class FakeHttpMcpServer : IDisposable
{
    private readonly Process _process;
    public int Port { get; }
    public string LogFile { get; }
    public string Url => $"http://127.0.0.1:{Port}/mcp/";

    public FakeHttpMcpServer(string logDir)
    {
        var l = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0);
        l.Start(); Port = ((IPEndPoint)l.LocalEndpoint).Port; l.Stop();
        LogFile = Path.Combine(logDir, "mcp-auth.log");
        var script = Path.Combine(AppContext.BaseDirectory, "Fixtures", "fake-http-mcp.mjs");
        var psi = new ProcessStartInfo("node") { UseShellExecute = false, CreateNoWindow = true };
        psi.ArgumentList.Add(script); psi.ArgumentList.Add(Port.ToString()); psi.ArgumentList.Add(LogFile);
        _process = Process.Start(psi)!;
        // wait until it accepts connections
        for (var i = 0; i < 50; i++)
        {
            try { using var c = new System.Net.Sockets.TcpClient(); c.Connect(IPAddress.Loopback, Port); return; }
            catch { Thread.Sleep(100); }
        }
        throw new TimeoutException("fake MCP server did not start");
    }

    public List<string> ReceivedAuthorizations()
        => File.Exists(LogFile)
            ? File.ReadAllLines(LogFile).Select(l => JsonNode.Parse(l)!["auth"]?.GetValue<string>() ?? "<none>").ToList()
            : [];

    public void Dispose() { try { _process.Kill(true); } catch { } }
}

// ---- config rewriting (OpenCode and Kilo share the entry) ---------------------------------------

public class GitHubConfigTests
{
    private const string Token = "ghp_" + "TESTTESTTESTTESTTESTTESTTESTTEST0123";
    private const string Ref = "{env:GITHUB_PERSONAL_ACCESS_TOKEN}";

    private static KiloSyncService Kilo() => new(new FakeKiloCli(valid: true, message: ""));

    [Fact]
    public void NewConfig_GetsEnabledGitHubServer_WithReferenceNotToken()
    {
        using var t = new TempDir();
        var file = t.File("kilo.json");
        var r = Kilo().ApplyGitHubAuth(file);
        Assert.True(r.Ok, r.Message);

        var gh = Json.Read(file)["mcp"]!["github"]!.AsObject();
        Assert.Equal("remote", Json.Str(gh["type"]));
        Assert.Equal("https://api.githubcopilot.com/mcp/", Json.Str(gh["url"]));
        Assert.Equal("Bearer " + Ref, Json.Str(gh["headers"]!["Authorization"]));
        Assert.True(gh["enabled"]!.GetValue<bool>());
        Assert.DoesNotContain("ghp_", File.ReadAllText(file));
    }

    [Fact]
    public void LegacyLocalEntry_WithPastedToken_IsFixedInPlace_AndOtherKeysKept()
    {
        using var t = new TempDir();
        var file = t.Write("opencode.json", $$"""
        { "mcp": { "github": { "type":"local","command":["npx","-y","@modelcontextprotocol/server-github"],
                   "enabled": true, "environment": { "GITHUB_PERSONAL_ACCESS_TOKEN": "{env:{{Token}}}", "OTHER":"keep" } },
                   "mine": { "type":"local","command":["x"],"enabled":true } } }
        """);
        // the legacy server is matched by key; its command is not the catalog one, so only the credential changes
        var r = new OpenCodeSyncService().ApplyGitHubAuth(file);
        Assert.True(r.Changed, r.Message);
        Assert.DoesNotContain("ghp_", r.Message);
        Assert.Contains("hard-coded token", r.Message);

        var text = File.ReadAllText(file);
        Assert.DoesNotContain(Token, text);
        var gh = JsonNode.Parse(text)!["mcp"]!["github"]!;
        Assert.Equal(Ref, Json.Str(gh["environment"]!["GITHUB_PERSONAL_ACCESS_TOKEN"]));
        Assert.Equal("keep", Json.Str(gh["environment"]!["OTHER"]));
        Assert.Equal("x", Json.Str(JsonNode.Parse(text)!["mcp"]!["mine"]!["command"]![0]));
    }

    [Fact]
    public void ExistingRemoteEntry_WithLiteralAuthorization_IsRepointed()
    {
        using var t = new TempDir();
        var file = t.Write("kilo.json", $$"""
        { "mcp": { "github": { "type":"remote","url":"https://api.githubcopilot.com/mcp/","enabled":false,
                   "headers": { "Authorization": "Bearer {{Token}}", "X-MCP-Readonly": "true" } } } }
        """);
        var r = Kilo().ApplyGitHubAuth(file);
        Assert.True(r.Ok, r.Message);
        var gh = Json.Read(file)["mcp"]!["github"]!;
        Assert.Equal("Bearer " + Ref, Json.Str(gh["headers"]!["Authorization"]));
        Assert.Equal("true", Json.Str(gh["headers"]!["X-MCP-Readonly"]));
        Assert.True(gh["enabled"]!.GetValue<bool>());
        Assert.DoesNotContain(Token, File.ReadAllText(file));
        Assert.DoesNotContain(Token, r.Message);
    }

    [Fact]
    public void SecondRun_ChangesNothing()
    {
        using var t = new TempDir();
        var file = t.File("kilo.json");
        Assert.True(Kilo().ApplyGitHubAuth(file).Ok);
        var before = File.ReadAllText(file);
        var again = Kilo().ApplyGitHubAuth(file);
        Assert.True(again.Ok);
        Assert.False(again.Wrote);
        Assert.Equal(before, File.ReadAllText(file));

        var oc = t.File("opencode.json");
        Assert.True(new OpenCodeSyncService().ApplyGitHubAuth(oc).Changed);
        Assert.False(new OpenCodeSyncService().ApplyGitHubAuth(oc).Changed);
    }

    [Fact]
    public void ServersLayout_UsesDisabledNotEnabled()
    {
        using var t = new TempDir();
        var file = t.Write("kilo.json", """{ "mcp": { "servers": { "mine": { "type":"local","command":["x"] } } } }""");
        Assert.True(Kilo().ApplyGitHubAuth(file).Ok);
        var gh = Json.Read(file)["mcp"]!["servers"]!["github"]!;
        Assert.Null(gh["enabled"]);
        Assert.Equal("Bearer " + Ref, Json.Str(gh["headers"]!["Authorization"]));
        Assert.NotNull(Json.Read(file)["mcp"]!["servers"]!["mine"]);
    }

    [Fact]
    public void Remove_DropsOnlyAnEntryThatIsExactlyOurs()
    {
        using var t = new TempDir();
        var file = t.File("kilo.json");
        Assert.True(Kilo().ApplyGitHubAuth(file).Ok);
        Assert.True(Kilo().RemoveGitHubAuth(file).Ok);
        Assert.Null(Json.Read(file)["mcp"]!["github"]);

        var custom = t.Write("custom.json", """
        { "mcp": { "github": { "type":"remote","url":"https://api.githubcopilot.com/mcp/","enabled":true,
                   "headers": { "Authorization": "Bearer {env:MY_OWN_VAR}" } } } }
        """);
        var r = Kilo().RemoveGitHubAuth(custom);
        Assert.Contains("left in place", r.Message);
        Assert.NotNull(Json.Read(custom)["mcp"]!["github"]);
    }

    [Fact]
    public void FirstChangeKeepsABackup_AndNoTempFilesRemain()
    {
        using var t = new TempDir();
        var file = t.Write("opencode.json", """{ "theme": "x" }""");
        Assert.True(new OpenCodeSyncService().ApplyGitHubAuth(file).Changed);
        Assert.Equal("""{ "theme": "x" }""", File.ReadAllText(file + ".llamalauncher.bak"));
        Assert.Empty(Directory.GetFiles(t.Path, "*.tmp", SearchOption.AllDirectories));
        Assert.Equal("x", Json.Str(Json.Read(file)["theme"]));
    }

    [Fact]
    public void UnusableFile_IsNotTouched()
    {
        using var t = new TempDir();
        var file = t.Write("kilo.json", "[1,2,3]");
        var r = Kilo().ApplyGitHubAuth(file);
        Assert.False(r.Ok);
        Assert.Equal("[1,2,3]", File.ReadAllText(file));
    }

    [Fact]
    public void WhenKiloRejectsTheResult_NothingIsWritten()
    {
        using var t = new TempDir();
        var file = t.Write("kilo.json", """{ "theme": "x" }""");
        var before = File.ReadAllText(file);
        var r = new KiloSyncService(new FakeKiloCli(valid: false, message: "Unrecognized key")).ApplyGitHubAuth(file);
        Assert.False(r.Ok);
        Assert.Equal(before, File.ReadAllText(file));
    }
}

// ---- the whole flow ----------------------------------------------------------------------------

public class GitHubAuthServiceTests
{
    private const string Token = "ghp_" + "TESTTESTTESTTESTTESTTESTTESTTEST0123";
    private static readonly IReadOnlySet<GitHubAuthService.Tool> All =
        new HashSet<GitHubAuthService.Tool> { GitHubAuthService.Tool.Kilo, GitHubAuthService.Tool.OpenCode, GitHubAuthService.Tool.ClaudeCode };

    private static (GitHubAuthService Svc, FakeUserEnvironment Env, FakeClaudeCli Claude) Make(FakeGitHubApi api, bool persist = true, string? envFailure = null)
    {
        var env = new FakeUserEnvironment(persist, envFailure);
        var claude = new FakeClaudeCli();
        var svc = new GitHubAuthService(env, new KiloSyncService(new FakeKiloCli(true, "")), new OpenCodeSyncService(),
                                        claude, new HttpClient(), api.Url);
        return (svc, env, claude);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("has space inside the token value 123")]
    [InlineData("short")]
    [InlineData("{env:GITHUB_PERSONAL_ACCESS_TOKEN}")]
    public void MalformedTokens_AreRefusedBeforeAnythingHappens(string? token)
        => Assert.NotNull(GitHubAuthService.FormatProblem(token));

    [Theory]
    [InlineData("ghp_" + "abcdefghijklmnopqrstuvwxyz0123456789", "classic")]
    [InlineData("github_pat_" + "11ABCDEFG0123456789_abcdefghijklmnopqrstuvwxyz", "fine-grained")]
    [InlineData("gho_" + "abcdefghijklmnopqrstuvwxyz0123456789", "not a personal access token")]
    [InlineData("abcdefghijklmnopqrstuvwxyz0123456789", "unrecognised")]
    public void TokenKind_IsRecognisedFromItsPrefix(string token, string expected)
        => Assert.Contains(expected, GitHubAuthService.Classify(token));

    [Fact]
    public async Task ValidToken_IsStoredOnce_AndEveryChosenToolIsPointedAtIt()
    {
        using var api = new FakeGitHubApi(_ => (200, """{"login":"octo"}""", "repo, read:org"));
        var (svc, env, claude) = Make(api);
        using var t = new TempDir();
        var kilo = t.File("kilo.json"); var oc = t.File("opencode.json");

        var report = await svc.AddAsync($"  {Token}\n", All, kilo, oc);

        Assert.True(report.Ok, string.Join("\n", report.Lines));
        Assert.Equal(Token, env.Values["GITHUB_PERSONAL_ACCESS_TOKEN"]);                 // trimmed
        Assert.Equal("Bearer " + Token, api.AuthHeaders[0]);                             // GitHub was asked about this token
        Assert.Contains("Bearer {env:GITHUB_PERSONAL_ACCESS_TOKEN}", File.ReadAllText(kilo));
        Assert.Contains("Bearer {env:GITHUB_PERSONAL_ACCESS_TOKEN}", File.ReadAllText(oc));
        Assert.Equal("Bearer ${GITHUB_PERSONAL_ACCESS_TOKEN}", claude.Servers["github"].Authorization);
        Assert.DoesNotContain(Token, File.ReadAllText(kilo));
        Assert.DoesNotContain(Token, File.ReadAllText(oc));
        Assert.All(report.Lines, l => Assert.DoesNotContain(Token, l));
        Assert.Contains(report.Lines, l => l.Contains("octo") && l.Contains("repo"));
    }

    [Theory]
    [InlineData(GitHubAuthService.Tool.Kilo)]
    [InlineData(GitHubAuthService.Tool.OpenCode)]
    [InlineData(GitHubAuthService.Tool.ClaudeCode)]
    public async Task OnlyTheChosenToolIsChanged(GitHubAuthService.Tool only)
    {
        using var api = new FakeGitHubApi(_ => (200, """{"login":"octo"}""", "repo"));
        var (svc, _, claude) = Make(api);
        using var t = new TempDir();
        var kilo = t.File("kilo.json"); var oc = t.File("opencode.json");

        var report = await svc.AddAsync(Token, new HashSet<GitHubAuthService.Tool> { only }, kilo, oc);

        Assert.True(report.Ok, string.Join("\n", report.Lines));
        Assert.Equal(only == GitHubAuthService.Tool.Kilo, File.Exists(kilo));
        Assert.Equal(only == GitHubAuthService.Tool.OpenCode, File.Exists(oc));
        Assert.Equal(only == GitHubAuthService.Tool.ClaudeCode, claude.Servers.ContainsKey("github"));
    }

    [Fact]
    public async Task TokenGitHubRejects_ChangesNothing()
    {
        using var api = new FakeGitHubApi(_ => (401, """{"message":"Bad credentials"}""", null));
        var (svc, env, claude) = Make(api);
        using var t = new TempDir();
        var kilo = t.File("kilo.json");

        var report = await svc.AddAsync(Token, All, kilo, t.File("opencode.json"));

        Assert.False(report.Ok);
        Assert.Empty(env.Values);
        Assert.False(File.Exists(kilo));
        Assert.Empty(claude.Servers);
        Assert.Contains("rejected", report.Lines[0]);
    }

    [Fact]
    public async Task WhenGitHubCannotBeReached_ItContinuesAndSaysSo()
    {
        var api = new FakeGitHubApi(_ => (200, "{}", null));
        var (svc, env, _) = Make(api);
        api.Dispose();                                   // nothing is listening any more
        using var t = new TempDir();

        var report = await svc.AddAsync(Token, new HashSet<GitHubAuthService.Tool> { GitHubAuthService.Tool.Kilo }, t.File("kilo.json"), null);

        Assert.True(report.Ok, string.Join("\n", report.Lines));
        Assert.Equal(Token, env.Values["GITHUB_PERSONAL_ACCESS_TOKEN"]);
        Assert.Contains(report.Lines, l => l.Contains("Could not reach GitHub"));
    }

    [Fact]
    public async Task WhenTheTokenCannotBeStored_NoConfigIsTouched()
    {
        using var api = new FakeGitHubApi(_ => (200, """{"login":"octo"}""", "repo"));
        var (svc, _, claude) = Make(api, envFailure: "access denied");
        using var t = new TempDir();
        var kilo = t.File("kilo.json");

        var report = await svc.AddAsync(Token, All, kilo, t.File("opencode.json"));

        Assert.False(report.Ok);
        Assert.False(File.Exists(kilo));
        Assert.Empty(claude.Servers);
        Assert.All(report.Lines, l => Assert.DoesNotContain(Token, l));
    }

    [Fact]
    public async Task ReplacingAnExistingToken_IsReported()
    {
        using var api = new FakeGitHubApi(_ => (200, """{"login":"octo"}""", "repo"));
        var (svc, env, _) = Make(api);
        env.Values["GITHUB_PERSONAL_ACCESS_TOKEN"] = "ghp_" + "OLDOLDOLDOLDOLDOLDOLDOLDOLDOLDOLD";
        using var t = new TempDir();

        var report = await svc.AddAsync(Token, new HashSet<GitHubAuthService.Tool> { GitHubAuthService.Tool.Kilo }, t.File("kilo.json"), null);

        Assert.Contains(report.Lines, l => l.Contains("replaced the value"));
        Assert.All(report.Lines, l => Assert.DoesNotContain("OLDOLD", l));
    }

    [Fact]
    public async Task ClassicTokenWithoutRepoScope_GetsAWarning()
    {
        using var api = new FakeGitHubApi(_ => (200, """{"login":"octo"}""", "read:user"));
        var (svc, _, _) = Make(api);
        using var t = new TempDir();
        var report = await svc.AddAsync(Token, new HashSet<GitHubAuthService.Tool> { GitHubAuthService.Tool.Kilo }, t.File("kilo.json"), null);
        Assert.Contains(report.Lines, l => l.Contains("without the \"repo\" scope"));
    }

    [Fact]
    public async Task NoToolChosen_IsRefused()
    {
        using var api = new FakeGitHubApi(_ => (200, "{}", null));
        var (svc, env, _) = Make(api);
        var report = await svc.AddAsync(Token, new HashSet<GitHubAuthService.Tool>(), null, null);
        Assert.False(report.Ok);
        Assert.Empty(env.Values);
    }

    [Fact]
    public async Task WhereTheTokenCannotBePersisted_TheUserIsTold()
    {
        using var api = new FakeGitHubApi(_ => (200, """{"login":"octo"}""", "repo"));
        var (svc, _, _) = Make(api, persist: false);
        using var t = new TempDir();
        var report = await svc.AddAsync(Token, new HashSet<GitHubAuthService.Tool> { GitHubAuthService.Tool.Kilo }, t.File("kilo.json"), null);
        Assert.Contains(report.Lines, l => l.Contains("shell profile"));
    }

    [Fact]
    public async Task ClaudeWithADifferentGitHubServer_IsLeftAlone()
    {
        using var api = new FakeGitHubApi(_ => (200, """{"login":"octo"}""", "repo"));
        var (svc, _, claude) = Make(api);
        claude.Servers["github"] = new ClaudeCli.McpEntry(true, "Local config", "stdio", "", "");
        var report = await svc.AddAsync(Token, new HashSet<GitHubAuthService.Tool> { GitHubAuthService.Tool.ClaudeCode }, null, null);
        Assert.False(report.Ok);
        Assert.Empty(claude.Calls);
        Assert.Contains(report.Lines, l => l.Contains("already defined"));
    }

    [Fact]
    public async Task ClaudeWithOurServerButAnOldCredential_IsReAddedWithTheReference()
    {
        using var api = new FakeGitHubApi(_ => (200, """{"login":"octo"}""", "repo"));
        var (svc, _, claude) = Make(api);
        claude.Servers["github"] = new ClaudeCli.McpEntry(true, "User config (available in all your projects)", "http",
                                                          "https://api.githubcopilot.com/mcp/", "Bearer ghp_" + "LITERALLITERALLITERAL");
        var report = await svc.AddAsync(Token, new HashSet<GitHubAuthService.Tool> { GitHubAuthService.Tool.ClaudeCode }, null, null);
        Assert.True(report.Ok, string.Join("\n", report.Lines));
        Assert.Equal(["remove github", "add github"], claude.Calls);
        Assert.Equal("Bearer ${GITHUB_PERSONAL_ACCESS_TOKEN}", claude.Servers["github"].Authorization);
    }

    [Fact]
    public async Task ClaudeNotInstalled_IsReportedNotFaked()
    {
        using var api = new FakeGitHubApi(_ => (200, """{"login":"octo"}""", "repo"));
        var env = new FakeUserEnvironment();
        var svc = new GitHubAuthService(env, new KiloSyncService(new FakeKiloCli(true, "")), new OpenCodeSyncService(),
                                        new FakeClaudeCli(installed: false), new HttpClient(), api.Url);
        var report = await svc.AddAsync(Token, new HashSet<GitHubAuthService.Tool> { GitHubAuthService.Tool.ClaudeCode }, null, null);
        Assert.False(report.Ok);
        Assert.Contains(report.Lines, l => l.Contains("not found"));
    }

    [Fact]
    public async Task Remove_UndoesWhatAddDid_AndCanDeleteTheToken()
    {
        using var api = new FakeGitHubApi(_ => (200, """{"login":"octo"}""", "repo"));
        var (svc, env, claude) = Make(api);
        using var t = new TempDir();
        var kilo = t.File("kilo.json"); var oc = t.File("opencode.json");
        Assert.True((await svc.AddAsync(Token, All, kilo, oc)).Ok);

        var report = svc.Remove(All, kilo, oc, deleteToken: true);

        Assert.True(report.Ok, string.Join("\n", report.Lines));
        Assert.Null(Json.Read(kilo)["mcp"]!["github"]);
        Assert.Null(Json.Read(oc)["mcp"]!["github"]);
        Assert.Empty(claude.Servers);
        Assert.Empty(env.Values);
    }
}

// ---- against the real tools ---------------------------------------------------------------------

public class GitHubAuthRealToolTests(ITestOutputHelper output)
{
    private const string Token = "ghp_" + "REALTOOLTESTREALTOOLTESTREALTOOL01";

    [RealKiloFact]
    public void Kilo_SendsTheTokenFromTheEnvironmentVariable_ThatTheConfigOnlyReferences()
    {
        using var t = new TempDir();
        var cfg = Path.Combine(t.Path, "cfg"); var proj = Path.Combine(t.Path, "proj");
        Directory.CreateDirectory(cfg); Directory.CreateDirectory(proj);
        using var server = new FakeHttpMcpServer(t.Path);

        var file = Path.Combine(cfg, "kilo.json");
        var r = new KiloSyncService(new KiloCli()).ApplyGitHubAuth(file);
        Assert.True(r.Ok, r.Message);

        // Kilo validated the file in ApplyGitHubAuth. Only the address changes, so no real GitHub is contacted.
        var text = File.ReadAllText(file).Replace("https://api.githubcopilot.com/mcp/", server.Url);
        File.WriteAllText(file, text);
        Assert.DoesNotContain(Token, text);

        var (_, outText) = RealKilo.RunWithEnv(cfg, proj,
            new Dictionary<string, string> { ["GITHUB_PERSONAL_ACCESS_TOKEN"] = Token }, "mcp", "list");
        output.WriteLine(outText);

        Assert.Contains("github", outText);
        Assert.Contains("connected", outText);
        Assert.Contains("Bearer " + Token, server.ReceivedAuthorizations());
    }

    [Fact]
    public void ClaudeCode_StoresAReference_AndSendsTheRealTokenToTheServer()
    {
        if (!new ClaudeCli().IsInstalled) { output.WriteLine("Claude Code CLI not installed: skipped"); return; }

        using var t = new TempDir();
        var claudeDir = Path.Combine(t.Path, "claude"); Directory.CreateDirectory(claudeDir);
        using var server = new FakeHttpMcpServer(t.Path);
        var env = new Dictionary<string, string>
        {
            ["CLAUDE_CONFIG_DIR"] = claudeDir,
            ["GITHUB_PERSONAL_ACCESS_TOKEN"] = Token
        };
        var cli = new ClaudeCli(null, env);

        var added = cli.AddHttpMcp("github", server.Url,
            new Dictionary<string, string> { ["Authorization"] = "Bearer ${GITHUB_PERSONAL_ACCESS_TOKEN}" });
        Assert.True(added.Ok, added.Message);

        var entry = cli.GetMcp("github");                       // also makes Claude Code contact the server
        Assert.True(entry.Exists);
        Assert.Contains("User", entry.Scope);
        Assert.Equal("http", entry.Type);
        Assert.Equal(server.Url, entry.Url);
        Assert.Equal("Bearer ${GITHUB_PERSONAL_ACCESS_TOKEN}", entry.Authorization);
        Assert.Contains("Bearer " + Token, server.ReceivedAuthorizations());

        // the secret never reached Claude Code's own config
        Assert.DoesNotContain(Token, File.ReadAllText(Path.Combine(claudeDir, ".claude.json")));

        Assert.True(cli.RemoveMcp("github").Ok);
        Assert.False(cli.GetMcp("github").Exists);
    }

    private static string? FindOpenCode()
    {
        var npm = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "npm",
                               "node_modules", "opencode-ai", "node_modules", "opencode-windows-x64", "bin", "opencode.exe");
        return File.Exists(npm) ? npm : null;
    }

    [Fact]
    public void OpenCode_SendsTheTokenFromTheEnvironmentVariable_ThatTheConfigOnlyReferences()
    {
        var exe = FindOpenCode();
        if (exe is null) { output.WriteLine("OpenCode not installed: skipped"); return; }

        using var t = new TempDir();
        var cfg = Path.Combine(t.Path, "cfg"); var proj = Path.Combine(t.Path, "proj");
        Directory.CreateDirectory(cfg); Directory.CreateDirectory(proj);
        using var server = new FakeHttpMcpServer(t.Path);

        var file = Path.Combine(cfg, "opencode.json");
        Assert.True(new OpenCodeSyncService().ApplyGitHubAuth(file).Changed);
        var text = File.ReadAllText(file).Replace("https://api.githubcopilot.com/mcp/", server.Url);
        File.WriteAllText(file, text);
        Assert.DoesNotContain(Token, text);

        var psi = new ProcessStartInfo(exe)
        {
            WorkingDirectory = proj, RedirectStandardOutput = true, RedirectStandardError = true,
            RedirectStandardInput = true, UseShellExecute = false, CreateNoWindow = true
        };
        psi.ArgumentList.Add("mcp"); psi.ArgumentList.Add("list");
        psi.Environment["NO_COLOR"] = "1"; psi.Environment.Remove("FORCE_COLOR");
        psi.Environment["OPENCODE_CONFIG_DIR"] = cfg;
        // keep the user's own global config and any downloads out of the test
        psi.Environment["XDG_CONFIG_HOME"] = Path.Combine(t.Path, "xdg-config");
        psi.Environment["XDG_DATA_HOME"] = Path.Combine(t.Path, "xdg-data");
        psi.Environment["XDG_CACHE_HOME"] = Path.Combine(t.Path, "xdg-cache");
        psi.Environment["XDG_STATE_HOME"] = Path.Combine(t.Path, "xdg-state");
        psi.Environment["GITHUB_PERSONAL_ACCESS_TOKEN"] = Token;
        using var p = Process.Start(psi)!;
        p.StandardInput.Close();
        var o = p.StandardOutput.ReadToEndAsync(); var e = p.StandardError.ReadToEndAsync();
        Assert.True(p.WaitForExit(60_000), "opencode timed out");
        output.WriteLine(o.Result + e.Result);

        Assert.Contains("Bearer " + Token, server.ReceivedAuthorizations());
    }
}
