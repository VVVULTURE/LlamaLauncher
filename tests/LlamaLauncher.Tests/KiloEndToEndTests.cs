using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using LlamaLauncher.Services;
using Xunit;
using Xunit.Abstractions;

namespace LlamaLauncher.Tests;

/// <summary>
/// A minimal OpenAI-compatible chat endpoint standing in for llama-server. It records every request
/// and answers from a script, so a test can drive the real Kilo CLI without loading a model.
/// </summary>
public sealed class FakeLlamaServer : IDisposable
{
    public abstract record Reply;
    public sealed record Text(string Content) : Reply;
    public sealed record ToolCall(string Name, string ArgsJson) : Reply;

    private readonly HttpListener _listener = new();
    private readonly Func<int, JsonObject, Reply> _script;
    private readonly CancellationTokenSource _cts = new();
    private int _turn;

    public int Port { get; }
    public List<(string Path, JsonObject Body)> Requests { get; } = [];

    public FakeLlamaServer(Func<int, JsonObject, Reply> script)
    {
        _script = script;
        var l = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0);
        l.Start(); Port = ((IPEndPoint)l.LocalEndpoint).Port; l.Stop();
        _listener.Prefixes.Add($"http://127.0.0.1:{Port}/");
        _listener.Start();
        _ = Task.Run(Loop);
    }

    private async Task Loop()
    {
        while (!_cts.IsCancellationRequested)
        {
            HttpListenerContext ctx;
            try { ctx = await _listener.GetContextAsync(); } catch { return; }
            _ = Task.Run(() => Handle(ctx));
        }
    }

    private void Handle(HttpListenerContext ctx)
    {
        try
        {
            var path = ctx.Request.Url!.AbsolutePath;
            string body;
            using (var sr = new StreamReader(ctx.Request.InputStream, Encoding.UTF8)) body = sr.ReadToEnd();

            if (path.EndsWith("/models"))
            {
                Write(ctx, "application/json", """{"object":"list","data":[{"id":"e2e-model","object":"model"}]}""");
                return;
            }
            if (!path.EndsWith("/chat/completions")) { ctx.Response.StatusCode = 404; ctx.Response.Close(); return; }

            var json = (JsonNode.Parse(body) as JsonObject) ?? new JsonObject();
            int turn;
            lock (Requests) { Requests.Add((path, json)); turn = _turn++; }
            var reply = _script(turn, json);
            var stream = json["stream"]?.GetValue<bool>() ?? false;
            var model = json["model"]?.GetValue<string>() ?? "e2e-model";

            if (!stream) { Write(ctx, "application/json", NonStream(model, reply)); return; }

            ctx.Response.ContentType = "text/event-stream";
            var sb = new StringBuilder();
            void Chunk(object delta, string? finish) => sb.Append("data: ").Append(new JsonObject
            {
                ["id"] = "chatcmpl-e2e", ["object"] = "chat.completion.chunk", ["created"] = 1, ["model"] = model,
                ["choices"] = new JsonArray(new JsonObject
                {
                    ["index"] = 0, ["delta"] = JsonNode.Parse(System.Text.Json.JsonSerializer.Serialize(delta)),
                    ["finish_reason"] = finish
                })
            }.ToJsonString()).Append("\n\n");

            if (reply is Text t)
            {
                Chunk(new { role = "assistant", content = "" }, null);
                Chunk(new { content = t.Content }, null);
                Chunk(new { }, "stop");
            }
            else if (reply is ToolCall c)
            {
                Chunk(new { role = "assistant", content = (string?)null }, null);
                Chunk(new
                {
                    tool_calls = new[] { new { index = 0, id = "call_e2e_" + turn, type = "function",
                                               function = new { name = c.Name, arguments = c.ArgsJson } } }
                }, null);
                Chunk(new { }, "tool_calls");
            }
            // usage chunk, as llama-server sends when asked
            sb.Append("data: ").Append(new JsonObject
            {
                ["id"] = "chatcmpl-e2e", ["object"] = "chat.completion.chunk", ["created"] = 1, ["model"] = model,
                ["choices"] = new JsonArray(),
                ["usage"] = new JsonObject { ["prompt_tokens"] = 10, ["completion_tokens"] = 5, ["total_tokens"] = 15 }
            }.ToJsonString()).Append("\n\ndata: [DONE]\n\n");
            Write(ctx, "text/event-stream", sb.ToString());
        }
        catch { try { ctx.Response.Abort(); } catch { } }
    }

    private static string NonStream(string model, Reply reply)
    {
        var message = new JsonObject { ["role"] = "assistant" };
        string finish = "stop";
        if (reply is Text t) message["content"] = t.Content;
        else if (reply is ToolCall c)
        {
            message["content"] = null;
            message["tool_calls"] = new JsonArray(new JsonObject
            {
                ["id"] = "call_e2e", ["type"] = "function",
                ["function"] = new JsonObject { ["name"] = c.Name, ["arguments"] = c.ArgsJson }
            });
            finish = "tool_calls";
        }
        return new JsonObject
        {
            ["id"] = "chatcmpl-e2e", ["object"] = "chat.completion", ["created"] = 1, ["model"] = model,
            ["choices"] = new JsonArray(new JsonObject { ["index"] = 0, ["message"] = message, ["finish_reason"] = finish }),
            ["usage"] = new JsonObject { ["prompt_tokens"] = 10, ["completion_tokens"] = 5, ["total_tokens"] = 15 }
        }.ToJsonString();
    }

    private static void Write(HttpListenerContext ctx, string type, string text)
    {
        var bytes = Encoding.UTF8.GetBytes(text);
        ctx.Response.ContentType = type;
        ctx.Response.ContentLength64 = bytes.Length;
        ctx.Response.OutputStream.Write(bytes);
        ctx.Response.Close();
    }

    public void Dispose() { _cts.Cancel(); try { _listener.Stop(); _listener.Close(); } catch { } }
}

/// <summary>
/// Drives the real Kilo CLI against a fake llama-server, with Kilo configured only by
/// <see cref="KiloSyncService"/>. This is the closest check to "does it work" that needs no GPU.
/// </summary>
public class KiloEndToEndTests(ITestOutputHelper output)
{
    private const string Alias = "e2e-model";

    private static (string Cfg, string Proj, string File) Setup(TempDir t)
    {
        var cfg = Path.Combine(t.Path, "cfg"); var proj = Path.Combine(t.Path, "proj");
        Directory.CreateDirectory(cfg); Directory.CreateDirectory(proj);
        return (cfg, proj, Path.Combine(cfg, "kilo.json"));
    }

    private static string FirstToolName(JsonObject request, string preferred)
    {
        var names = request["tools"]?.AsArray().Select(x => x!["function"]!["name"]!.GetValue<string>()).ToList() ?? [];
        Assert.Contains(preferred, names);
        return preferred;
    }

    /// <summary>Builds tool arguments from the tool's own JSON schema, so the test does not hard-code Kilo's parameter names.</summary>
    private static string ArgsFor(JsonObject request, string tool, string filePath)
    {
        var fn = request["tools"]!.AsArray().First(x => x!["function"]!["name"]!.GetValue<string>() == tool)!["function"]!;
        var props = fn["parameters"]!["properties"]!.AsObject();
        var args = new JsonObject();
        foreach (var p in props)
        {
            if (p.Key.Contains("path", StringComparison.OrdinalIgnoreCase)) args[p.Key] = filePath;
            else if (p.Key.Contains("content", StringComparison.OrdinalIgnoreCase)) args[p.Key] = "hello from e2e";
        }
        return args.ToJsonString();
    }

    private static string? LastToolResult(JsonObject request)
    {
        var msgs = request["messages"]!.AsArray();
        for (var i = msgs.Count - 1; i >= 0; i--)
            if (msgs[i]!["role"]!.GetValue<string>() == "tool")
                return msgs[i]!["content"] switch
                {
                    JsonValue v when v.TryGetValue<string>(out var s) => s,
                    JsonArray a => string.Join(" ", a.Select(x => x?["text"]?.ToString())),
                    var other => other?.ToJsonString()
                };
        return null;
    }

    [RealKiloFact]
    public void Kilo_TalksToTheServer_UsingTheModelNameAndProviderLlamaLauncherWrote()
    {
        using var t = new TempDir();
        var (cfg, proj, file) = Setup(t);
        using var server = new FakeLlamaServer((_, _) => new FakeLlamaServer.Text("pong from fake llama-server"));

        var sync = new KiloSyncService(new KiloCli()).Sync(file, Alias, "E2E model", 32768, "127.0.0.1", server.Port);
        Assert.True(sync.Ok, sync.Message);

        var (exit, outText) = RealKilo.Run(cfg, proj, "run", "say pong", "--model", $"llama-local/{Alias}", "--dir", proj);
        output.WriteLine(outText);

        Assert.Equal(0, exit);
        Assert.Contains("pong from fake llama-server", outText);
        Assert.NotEmpty(server.Requests);
        var first = server.Requests[0];
        Assert.EndsWith("/v1/chat/completions", first.Path);
        Assert.Equal(Alias, first.Body["model"]!.GetValue<string>());
        Assert.NotNull(first.Body["tools"]);                         // Kilo sent its tool definitions: tool_call is honoured
        Assert.True(first.Body["tools"]!.AsArray().Count > 0);
    }

    /// <summary>Runs one scripted "write a file" tool call under the given permission and reports what happened.</summary>
    private (bool Created, bool ModelWasToldItSucceeded) RunWriteUnder(string permissionKey, string action)
    {
        using var t = new TempDir();
        var (cfg, proj, file) = Setup(t);
        var target = Path.Combine(proj, $"out-{permissionKey}-{action}.txt");
        string? toolResult = null;

        using var server = new FakeLlamaServer((turn, req) =>
        {
            if (turn == 0)
                return new FakeLlamaServer.ToolCall(FirstToolName(req, "write"), ArgsFor(req, "write", target));
            toolResult = LastToolResult(req);
            return new FakeLlamaServer.Text("finished");
        });

        var svc = new KiloSyncService(new KiloCli());
        Assert.True(svc.Sync(file, Alias, "E2E", 32768, "127.0.0.1", server.Port).Ok);
        var applied = svc.ApplyFeatures(file, new KiloFeatures([], TestCatalog.Ids(), false,
            new Dictionary<string, string> { [permissionKey] = action }));
        Assert.True(applied.Ok, applied.Message);

        var (exit, outText) = RealKilo.Run(cfg, proj, "run", "create the file", "--model", $"llama-local/{Alias}", "--dir", proj);
        output.WriteLine($"[{permissionKey}={action}] exit={exit} created={File.Exists(target)} toolResult={toolResult}{Environment.NewLine}{outText}");
        var told = server.Requests.Any(r => r.Body.ToJsonString().Contains("Wrote file successfully"));
        return (File.Exists(target), told);
    }

    [RealKiloFact]
    public void FileWrites_AreGovernedByTheEditPermission()
    {
        var allowed = RunWriteUnder("edit", "allow");
        var denied = RunWriteUnder("edit", "deny");

        Assert.True(allowed.Created, "edit=allow should let Kilo's write tool create the file");
        Assert.True(allowed.ModelWasToldItSucceeded);
        Assert.False(denied.Created, "edit=deny must stop Kilo's write tool creating the file");
        Assert.False(denied.ModelWasToldItSucceeded, "no request may report a successful write when it was denied");
    }

    /// <summary>
    /// Pins down a Kilo 7.8.40 quirk that the Setup UI relies on: a "write" permission does NOT stop the
    /// write tool, which is why Setup has no "write" row. If a newer Kilo starts honouring it, this test
    /// fails and the permission list should be revisited.
    /// </summary>
    [RealKiloFact]
    public void AWritePermissionRule_DoesNotStopTheWriteTool_InThisKiloVersion()
    {
        var r = RunWriteUnder("write", "deny");
        Assert.True(r.Created,
            "Kilo now honours a 'write' permission; add a 'write' row to KiloPermissions.Tools and update this test.");
    }
}
