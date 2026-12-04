using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Text;
using System.Text.Json.Nodes;
using LlamaLauncher.Models;
using LlamaLauncher.Services;
using Xunit;

namespace LlamaLauncher.Tests;

/// <summary>
/// Setup's "Push notifications": the Pushover client, the agent event listener, turning hook and
/// plugin payloads into notifications, and installing / removing the hooks and plugin.
/// </summary>
public class PushNotificationTests
{
    private static readonly string Token = new('a', 30);
    private static readonly string User = new('B', 30);

    // ---- Pushover client -------------------------------------------------------------------

    [Fact]
    public async Task Send_PostsTheFormAndClipsTheMessage()
    {
        var handler = new FakePushover { Body = """{"status":1,"request":"r"}""", Remaining = 9876 };
        using var client = new PushoverClient(handler);

        var result = await client.SendAsync(Token, User, "phone", new PushMessage("Title", new string('x', 2000)));

        Assert.True(result.Ok);
        Assert.Contains("9,876", result.Message);
        Assert.Equal(PushoverClient.MessagesUrl, handler.LastUrl);
        var form = Parse(handler.LastBody!);
        Assert.Equal(Token, form["token"]);
        Assert.Equal(User, form["user"]);
        Assert.Equal("phone", form["device"]);
        Assert.Equal(PushoverClient.MaxMessage, form["message"].Length);
        Assert.EndsWith("…", form["message"]);
    }

    [Fact]
    public async Task Send_ReportsPushoversErrors()
    {
        var handler = new FakePushover
        {
            Code = HttpStatusCode.BadRequest,
            Body = """{"user":"invalid","errors":["user identifier is invalid"],"status":0,"request":"x"}"""
        };
        using var client = new PushoverClient(handler);

        var result = await client.SendAsync(Token, User, "", new PushMessage("T", "m"));

        Assert.False(result.Ok);
        Assert.Contains("user identifier is invalid", result.Message);
        Assert.False(Parse(handler.LastBody!).ContainsKey("device"));
    }

    [Fact]
    public async Task Validate_ListsDevices()
    {
        var handler = new FakePushover { Body = """{"status":1,"group":0,"devices":["pixel","desk"],"request":"r"}""" };
        using var client = new PushoverClient(handler);

        var result = await client.ValidateAsync(Token, User, "");

        Assert.True(result.Ok);
        Assert.Equal(new[] { "pixel", "desk" }, result.Devices!.ToArray());
        Assert.Equal(PushoverClient.ValidateUrl, handler.LastUrl);
    }

    [Theory]
    [InlineData("abc", false)]
    [InlineData("aaaaaaaaaaaaaaaaaaaaaaaaaaaaaa", true)]
    [InlineData("aaaaaaaaaaaaaaaaaaaaaaaaaaaaa-", false)]
    public void KeyShape(string key, bool ok) => Assert.Equal(ok, PushoverClient.CheckKeyShape(key, "k") is null);

    // ---- Listener ----------------------------------------------------------------------------

    [Fact]
    public async Task Listener_AcceptsTheRightSecretOnly()
    {
        var port = FreePort();
        var got = new List<(string Source, string Body)>();
        using var received = new SemaphoreSlim(0);
        using var listener = AgentEventListener.Start(port, "s3cret", AgentEventListener.BindAddressesFor(""), new List<string>());
        listener.Received += (s, b) => { lock (got) got.Add((s, b)); received.Release(); };
        using var http = new HttpClient();

        var ok = await http.PostAsync(AgentEventListener.UrlFor("", port, "s3cret", "claude"),
            new StringContent("""{"hook_event_name":"Stop"}""", Encoding.UTF8, "application/json"));
        var wrong = await http.PostAsync(AgentEventListener.UrlFor("", port, "nope", "claude"), new StringContent("{}"));

        Assert.Equal(HttpStatusCode.NoContent, ok.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, wrong.StatusCode);
        Assert.True(await received.WaitAsync(2000));
        Assert.Equal("claude", got.Single().Source);
    }

    [Fact]
    public async Task Listener_ReadsChunkedBodies()
    {
        var port = FreePort();
        string? body = null;
        using var received = new SemaphoreSlim(0);
        using var listener = AgentEventListener.Start(port, "s", new[] { IPAddress.Loopback }, new List<string>());
        listener.Received += (_, b) => { body = b; received.Release(); };

        using var tcp = new TcpClient();
        await tcp.ConnectAsync(IPAddress.Loopback, port);
        var json = """{"kind":"done"}""";
        var request = "POST /llamalauncher/s/kilo HTTP/1.1\r\nHost: x\r\nTransfer-Encoding: chunked\r\n\r\n" +
                      $"5\r\n{json[..5]}\r\n{json.Length - 5:x}\r\n{json[5..]}\r\n0\r\n\r\n";
        await tcp.GetStream().WriteAsync(Encoding.ASCII.GetBytes(request));

        Assert.True(await received.WaitAsync(2000));
        Assert.Equal(json, body);
    }

    [Fact]
    public void Listener_BindsTheAgentsAddressToo()
    {
        Assert.Equal(new[] { IPAddress.Loopback }, AgentEventListener.BindAddressesFor("").ToArray());
        Assert.Equal(2, AgentEventListener.BindAddressesFor("192.168.2.121").Count);
        Assert.Equal(new[] { IPAddress.Any }, AgentEventListener.BindAddressesFor("0.0.0.0").ToArray());
        Assert.Equal("http://127.0.0.1:47321/llamalauncher/x/kilo", AgentEventListener.UrlFor("", 47321, "x", "kilo"));
    }

    // ---- Payloads ----------------------------------------------------------------------------

    [Fact]
    public void ClaudeStop_IsFinished_WithTheReplysFirstParagraph()
    {
        var e = PushNotifier.FromClaudeHook("""
            {"session_id":"s","cwd":"C:\\src\\LlamaLauncher","hook_event_name":"Stop","stop_hook_active":false,
             "last_assistant_message":"All tests pass.\n\nMore detail.","background_tasks":[],"session_crons":[]}
            """)!;

        Assert.Equal(PushEventKind.AgentDone, e.Kind);
        var message = PushNotifier.Format(e, includeReply: true);
        Assert.Equal("Claude Code finished (LlamaLauncher)", message.Title);
        Assert.Equal("All tests pass.", message.Message);
        Assert.DoesNotContain("All tests", PushNotifier.Format(e, includeReply: false).Message);
    }

    [Theory]
    [InlineData("""{"hook_event_name":"Notification","notification_type":"permission_prompt","message":"Claude needs your permission to use Bash"}""", PushEventKind.AgentWaiting)]
    [InlineData("""{"hook_event_name":"Notification","notification_type":"elicitation_dialog","message":"form"}""", PushEventKind.AgentWaiting)]
    [InlineData("""{"hook_event_name":"StopFailure","error":"rate_limit","last_assistant_message":"API Error: Rate limit reached"}""", PushEventKind.AgentError)]
    public void ClaudeHooks_Map(string json, PushEventKind kind) => Assert.Equal(kind, PushNotifier.FromClaudeHook(json)!.Kind);

    [Theory]
    [InlineData("""{"hook_event_name":"Notification","notification_type":"idle_prompt"}""")]
    [InlineData("""{"hook_event_name":"Notification","notification_type":"auth_success"}""")]
    [InlineData("""{"hook_event_name":"Stop","background_tasks":[{"id":"1","type":"shell"}]}""")]
    [InlineData("""{"hook_event_name":"PreToolUse"}""")]
    [InlineData("not json")]
    public void ClaudeHooks_Ignored(string json) => Assert.Null(PushNotifier.FromClaudeHook(json));

    [Fact]
    public void PluginPayload_Maps()
    {
        var e = PushNotifier.FromSource("kilo", """{"kind":"waiting","message":"Permission needed: bash","session":"s1","directory":"/work/proj"}""")!;
        Assert.Equal(("Kilo", PushEventKind.AgentWaiting, "proj"), (e.Agent, e.Kind, e.Project));
        Assert.Null(PushNotifier.FromSource("opencode", """{"kind":"other"}"""));
    }

    // ---- Notifier ----------------------------------------------------------------------------

    [Fact]
    public async Task Notifier_SendsOnlyTickedKinds_AndCollapsesRepeats()
    {
        var now = new DateTime(2026, 12, 4, 6, 0, 0, DateTimeKind.Utc);
        var handler = new FakePushover { Body = """{"status":1}""" };
        using var notifier = new PushNotifier(new PushoverClient(handler), () => now);
        var settings = new PushSettings { Enabled = true, UserKey = User, AppToken = Token };
        notifier.Configure(settings);
        var done = new PushEvent(PushEventKind.AgentDone, "Claude Code", Session: "s");

        Assert.True((await notifier.NotifyAsync(done)).Ok);
        Assert.False((await notifier.NotifyAsync(done)).Ok);             // repeat
        now += PushNotifier.RepeatWindow + TimeSpan.FromSeconds(1);
        Assert.True((await notifier.NotifyAsync(done)).Ok);
        Assert.False((await notifier.NotifyAsync(new PushEvent(PushEventKind.ModelReady, ""))).Ok); // off by default

        settings.Enabled = false;
        notifier.Configure(settings);
        Assert.False((await notifier.NotifyAsync(new PushEvent(PushEventKind.Test, ""))).Ok);
        Assert.Equal(2, handler.Calls);
    }

    // ---- Claude Code hooks -------------------------------------------------------------------

    [Fact]
    public void ClaudeHooks_InstallRepointAndRemove_KeepTheUsersOwnHooks()
    {
        using var t = new TempDir();
        var path = t.Write("settings.json", """
            { "env": { "ANTHROPIC_BASE_URL": "http://127.0.0.1:8080" },
              "hooks": { "Stop": [ { "hooks": [ { "type": "command", "command": "say done" } ] } ] } }
            """);
        const string first = "http://127.0.0.1:47321/llamalauncher/a/claude";
        const string second = "http://192.168.2.121:47321/llamalauncher/a/claude";

        Assert.True(NotifyHookInstaller.InstallClaude(path, first).Changed);
        Assert.Equal(HookState.Installed, NotifyHookInstaller.ClaudeState(path, first));
        Assert.Equal(HookState.Outdated, NotifyHookInstaller.ClaudeState(path, second));

        NotifyHookInstaller.InstallClaude(path, second);
        var hooks = Json.Read(path)["hooks"]!.AsObject();
        var stop = hooks["Stop"]!.AsArray();
        Assert.Equal(2, stop.Count);                                   // the user's + one of ours
        Assert.Equal(second, Json.Str(stop[1]!["hooks"]![0]!["url"]));
        Assert.Equal("http", Json.Str(stop[1]!["hooks"]![0]!["type"]));
        Assert.Single(hooks["Notification"]!.AsArray());
        Assert.Single(hooks["StopFailure"]!.AsArray());

        Assert.True(NotifyHookInstaller.RemoveClaude(path).Changed);
        var after = Json.Read(path);
        Assert.Single(after["hooks"]!["Stop"]!.AsArray());
        Assert.Null(after["hooks"]!["Notification"]);
        Assert.NotNull(after["env"]);
        Assert.Equal(HookState.NotInstalled, NotifyHookInstaller.ClaudeState(path, second));
    }

    // ---- OpenCode / Kilo plugin --------------------------------------------------------------

    [Fact]
    public void PluginFolder_FollowsEachAgentsDiscoveryRules()
    {
        using var t = new TempDir();
        Assert.Equal(Path.Combine(t.Path, "opencode", "plugins"),
            NotifyHookInstaller.PluginFolder(Path.Combine(t.Path, "opencode", "opencode.json"), "opencode"));
        Assert.Equal(Path.Combine(t.Path, "proj", ".opencode", "plugins"),
            NotifyHookInstaller.PluginFolder(Path.Combine(t.Path, "proj", "opencode.json"), "opencode"));
        Assert.Equal(Path.Combine(t.Path, "kilo", "plugins"),
            NotifyHookInstaller.PluginFolder(Path.Combine(t.Path, "kilo", "kilo.jsonc"), "kilo"));
    }

    [Fact]
    public void Plugin_InstallStateRemove_AndLeavesForeignFilesAlone()
    {
        using var t = new TempDir();
        var config = Path.Combine(t.Path, "kilo", "kilo.jsonc");
        const string url = "http://127.0.0.1:47321/llamalauncher/x/kilo";

        Assert.True(NotifyHookInstaller.InstallPlugin("Kilo", config, "kilo", url).Changed);
        var file = Path.Combine(t.Path, "kilo", "plugins", NotifyHookInstaller.PluginFileName);
        var source = File.ReadAllText(file);
        Assert.Contains("const LL_URL = \"" + url + "\";", source);
        Assert.Contains("export default {", source);
        Assert.Contains("async server(input)", source);
        Assert.Contains("async setup(ctx)", source);
        Assert.Equal(HookState.Installed, NotifyHookInstaller.PluginState(config, "kilo", url));
        Assert.Equal(HookState.Outdated, NotifyHookInstaller.PluginState(config, "kilo", url + "2"));

        Assert.True(NotifyHookInstaller.RemovePlugin("Kilo", config, "kilo").Changed);
        Assert.False(File.Exists(file));

        File.WriteAllText(file, "// my own plugin\n");
        Assert.False(NotifyHookInstaller.InstallPlugin("Kilo", config, "kilo", url).Changed);
        Assert.False(NotifyHookInstaller.RemovePlugin("Kilo", config, "kilo").Changed);
        Assert.Equal("// my own plugin\n", File.ReadAllText(file));
    }

    // ---- Config ------------------------------------------------------------------------------

    [Fact]
    public void Config_OldFilesGetPushOff_AndBadValuesAreRepaired()
    {
        using var t = new TempDir();
        var old = new ConfigService(t.Write("old.json", """{ "Models": {} }""")).Load();
        Assert.False(old.Push.Enabled);
        Assert.True(old.Push.NotifyAgentWaiting);
        Assert.False(old.Push.NotifyModelReady);

        var svc = new ConfigService(t.Write("bad.json", """{ "Push": { "Enabled": true, "UserKey": null, "ListenPort": 80 }, "Models": {} }"""));
        var bad = svc.Load();
        Assert.Equal(string.Empty, bad.Push.UserKey);
        Assert.Equal(PushSettings.DefaultListenPort, bad.Push.ListenPort);
        Assert.Contains("port", svc.LoadWarning);
    }

    // ---- Helpers -----------------------------------------------------------------------------

    private static Dictionary<string, string> Parse(string form)
        => form.Split('&').Select(p => p.Split('=', 2))
               .ToDictionary(p => p[0], p => Uri.UnescapeDataString(p[1].Replace('+', ' ')));

    private static int FreePort()
    {
        var l = new TcpListener(IPAddress.Loopback, 0);
        l.Start();
        var port = ((IPEndPoint)l.LocalEndpoint).Port;
        l.Stop();
        return port;
    }

    private sealed class FakePushover : HttpMessageHandler
    {
        public HttpStatusCode Code { get; init; } = HttpStatusCode.OK;
        public string Body { get; init; } = "{}";
        public int? Remaining { get; init; }
        public string? LastUrl { get; private set; }
        public string? LastBody { get; private set; }
        public int Calls { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Calls++;
            LastUrl = request.RequestUri!.ToString();
            LastBody = request.Content is null ? null : await request.Content.ReadAsStringAsync(cancellationToken);
            var response = new HttpResponseMessage(Code) { Content = new StringContent(Body) };
            if (Remaining is { } n) response.Headers.Add("X-Limit-App-Remaining", n.ToString(System.Globalization.CultureInfo.InvariantCulture));
            return response;
        }
    }
}
