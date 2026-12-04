using System;
using System.Collections.Generic;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using LlamaLauncher.Models;

namespace LlamaLauncher.Services;

/// <summary>The kinds of event LlamaLauncher can push to the phone.</summary>
public enum PushEventKind
{
    /// <summary>A coding agent is waiting on you: permission, a question, an MCP form.</summary>
    AgentWaiting,
    /// <summary>A coding agent finished its turn.</summary>
    AgentDone,
    /// <summary>A coding agent's turn ended with an error.</summary>
    AgentError,
    /// <summary>A model finished loading.</summary>
    ModelReady,
    /// <summary>llama-server exited on its own.</summary>
    ServerExited,
    /// <summary>The Setup "Send test" button.</summary>
    Test
}

/// <summary>One event, before it is checked against the user's choices and sent.</summary>
/// <param name="Kind">What happened.</param>
/// <param name="Agent">"Claude Code", "OpenCode", "Kilo", or empty for LlamaLauncher's own events.</param>
/// <param name="Detail">The agent's own words (prompt text, question, error), may be empty.</param>
/// <param name="Project">Folder name of the project the agent works in, may be empty.</param>
/// <param name="Session">Agent session id, to tell sessions apart when collapsing repeats.</param>
/// <param name="Reply">Start of the agent's last reply (finished events), may be empty.</param>
public sealed record PushEvent(PushEventKind Kind, string Agent, string Detail = "", string Project = "",
                               string Session = "", string Reply = "");

/// <summary>
/// Turns agent hook and plugin payloads into <see cref="PushEvent"/>s and sends the ones the
/// user ticked to Pushover. Repeats of the same event from the same session within
/// <see cref="RepeatWindow"/> are dropped, so a burst (several permission prompts in a row)
/// is one notification.
/// </summary>
public sealed class PushNotifier : IDisposable
{
    public static readonly TimeSpan RepeatWindow = TimeSpan.FromSeconds(20);

    private readonly PushoverClient _client;
    private readonly Func<DateTime> _clock;
    private readonly Dictionary<string, DateTime> _recent = new(StringComparer.Ordinal);
    private readonly SemaphoreSlim _sendGate = new(2, 2); // Pushover asks for at most 2 connections
    private readonly object _lock = new();
    private PushSettings _settings = new();

    /// <summary>Called (on a background thread) with a line for the app log, for sends that failed or were skipped.</summary>
    public Action<string>? Log { get; set; }

    public PushNotifier(PushoverClient? client = null, Func<DateTime>? clock = null)
    {
        _client = client ?? new PushoverClient();
        _clock = clock ?? (() => DateTime.UtcNow);
    }

    /// <summary>Takes a copy of the settings to use from now on.</summary>
    public void Configure(PushSettings settings)
    {
        lock (_lock)
        {
            _settings = new PushSettings
            {
                Enabled = settings.Enabled,
                UserKey = settings.UserKey,
                AppToken = settings.AppToken,
                Device = settings.Device,
                NotifyAgentWaiting = settings.NotifyAgentWaiting,
                NotifyAgentDone = settings.NotifyAgentDone,
                NotifyAgentError = settings.NotifyAgentError,
                IncludeReplyPreview = settings.IncludeReplyPreview,
                NotifyModelReady = settings.NotifyModelReady,
                NotifyServerExited = settings.NotifyServerExited
            };
        }
    }

    /// <summary>Whether the current settings want this kind of event sent.</summary>
    public static bool Wants(PushSettings s, PushEventKind kind) => s.Enabled && kind switch
    {
        PushEventKind.AgentWaiting => s.NotifyAgentWaiting,
        PushEventKind.AgentDone => s.NotifyAgentDone,
        PushEventKind.AgentError => s.NotifyAgentError,
        PushEventKind.ModelReady => s.NotifyModelReady,
        PushEventKind.ServerExited => s.NotifyServerExited,
        PushEventKind.Test => true,
        _ => false
    };

    /// <summary>
    /// Sends <paramref name="e"/> when it is wanted and not a repeat. Returns what happened;
    /// never throws.
    /// </summary>
    public async Task<PushResult> NotifyAsync(PushEvent e, CancellationToken cancel = default)
    {
        PushSettings s;
        lock (_lock)
        {
            s = _settings;
            if (!Wants(s, e.Kind))
                return new PushResult(false, "Not selected in Setup.");
            if (e.Kind != PushEventKind.Test && IsRepeatLocked(e))
                return new PushResult(false, "Repeat of an event sent moments ago; skipped.");
        }

        if (PushoverClient.CheckKeyShape(s.AppToken, "The application token") is { } tokenProblem)
            return Report(e, new PushResult(false, tokenProblem));
        if (PushoverClient.CheckKeyShape(s.UserKey, "The user key") is { } userProblem)
            return Report(e, new PushResult(false, userProblem));

        var message = Format(e, s.IncludeReplyPreview);
        await _sendGate.WaitAsync(cancel).ConfigureAwait(false);
        try
        {
            var result = await _client.SendAsync(s.AppToken, s.UserKey, s.Device, message, cancel).ConfigureAwait(false);
            return Report(e, result);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return Report(e, new PushResult(false, ex.Message));
        }
        finally
        {
            _sendGate.Release();
        }
    }

    private PushResult Report(PushEvent e, PushResult result)
    {
        if (!result.Ok && e.Kind != PushEventKind.Test)
            Log?.Invoke($"Push notification not sent ({Format(e, false).Title}): {result.Message}");
        return result;
    }

    private bool IsRepeatLocked(PushEvent e)
    {
        var now = _clock();
        var key = $"{e.Kind}|{e.Agent}|{e.Session}|{e.Project}";
        // Forget old entries so the table stays small.
        if (_recent.Count > 64)
        {
            var stale = new List<string>();
            foreach (var (k, t) in _recent)
                if (now - t > RepeatWindow) stale.Add(k);
            foreach (var k in stale) _recent.Remove(k);
        }
        if (_recent.TryGetValue(key, out var last) && now - last < RepeatWindow)
            return true;
        _recent[key] = now;
        return false;
    }

    /// <summary>The title and text sent for an event.</summary>
    public static PushMessage Format(PushEvent e, bool includeReply)
    {
        var agent = string.IsNullOrWhiteSpace(e.Agent) ? "Coding agent" : e.Agent;
        var where = string.IsNullOrWhiteSpace(e.Project) ? string.Empty : $" ({e.Project})";
        switch (e.Kind)
        {
            case PushEventKind.AgentWaiting:
                return new PushMessage($"{agent} is waiting for you{where}",
                    string.IsNullOrWhiteSpace(e.Detail) ? $"{agent} needs your input." : e.Detail);
            case PushEventKind.AgentDone:
            {
                var text = includeReply && !string.IsNullOrWhiteSpace(e.Reply)
                    ? PushoverClient.Clip(OneParagraph(e.Reply), 300)
                    : $"{agent} finished and is ready for your next prompt.";
                return new PushMessage($"{agent} finished{where}", text);
            }
            case PushEventKind.AgentError:
                return new PushMessage($"{agent} stopped with an error{where}",
                    string.IsNullOrWhiteSpace(e.Detail) ? "The turn ended with an error." : e.Detail);
            case PushEventKind.ModelReady:
                return new PushMessage("Model ready", string.IsNullOrWhiteSpace(e.Detail) ? "llama-server is ready." : e.Detail);
            case PushEventKind.ServerExited:
                return new PushMessage("llama-server stopped", string.IsNullOrWhiteSpace(e.Detail) ? "llama-server exited." : e.Detail, Priority: 1);
            default:
                return new PushMessage("LlamaLauncher test",
                    string.IsNullOrWhiteSpace(e.Detail) ? "Push notifications from LlamaLauncher are working." : e.Detail);
        }
    }

    private static string OneParagraph(string text)
    {
        var t = text.Replace("\r\n", "\n").Trim();
        var cut = t.IndexOf("\n\n", StringComparison.Ordinal);
        return cut > 0 ? t[..cut] : t;
    }

    // ---- Agent payloads ----------------------------------------------------------------

    /// <summary>
    /// Reads a Claude Code hook payload (the JSON Claude Code posts for an HTTP hook). Returns
    /// null for hook events that are not worth a notification.
    /// </summary>
    public static PushEvent? FromClaudeHook(string json)
    {
        if (!TryParse(json, out var root)) return null;
        var hook = Str(root, "hook_event_name");
        var project = ProjectName(Str(root, "cwd"));
        var session = Str(root, "session_id");
        const string agent = "Claude Code";

        switch (hook)
        {
            case "Notification":
                var type = Str(root, "notification_type");
                // permission_prompt, elicitation_*: fire about 6 s after the prompt appears, only if
                // you haven't typed. idle_prompt repeats "finished" a minute later, so it's skipped.
                return type switch
                {
                    "permission_prompt" or "elicitation_dialog" or "elicitation_url_dialog" or "agent_needs_input"
                        => new PushEvent(PushEventKind.AgentWaiting, agent, Str(root, "message"), project, session),
                    "agent_completed"
                        => new PushEvent(PushEventKind.AgentDone, agent, Str(root, "message"), project, session),
                    _ => null
                };
            case "Stop":
                // Background tasks or scheduled wake-ups still pending: Claude will carry on by itself.
                if (NonEmptyArray(root, "background_tasks") || NonEmptyArray(root, "session_crons"))
                    return null;
                return new PushEvent(PushEventKind.AgentDone, agent, string.Empty, project, session,
                                     Str(root, "last_assistant_message"));
            case "StopFailure":
                var error = Str(root, "last_assistant_message");
                if (error.Length == 0) error = Str(root, "error");
                return new PushEvent(PushEventKind.AgentError, agent, error, project, session);
            default:
                return null;
        }
    }

    /// <summary>
    /// Reads what LlamaLauncher's OpenCode / Kilo plugin posts:
    /// <c>{"kind":"waiting|done|error","message":"...","reply":"...","session":"...","directory":"..."}</c>.
    /// </summary>
    public static PushEvent? FromPlugin(string agent, string json)
    {
        if (!TryParse(json, out var root)) return null;
        var kind = Str(root, "kind") switch
        {
            "waiting" => PushEventKind.AgentWaiting,
            "done" => PushEventKind.AgentDone,
            "error" => PushEventKind.AgentError,
            _ => (PushEventKind?)null
        };
        if (kind is null) return null;
        return new PushEvent(kind.Value, agent, Str(root, "message"), ProjectName(Str(root, "directory")),
                             Str(root, "session"), Str(root, "reply"));
    }

    /// <summary>The listener's source name for each agent.</summary>
    public static PushEvent? FromSource(string source, string json) => source switch
    {
        "claude" => FromClaudeHook(json),
        "opencode" => FromPlugin("OpenCode", json),
        "kilo" => FromPlugin("Kilo", json),
        _ => null
    };

    private static bool TryParse(string json, out JsonElement root)
    {
        root = default;
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind != JsonValueKind.Object) return false;
            root = doc.RootElement.Clone();
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static string Str(JsonElement root, string name)
        => root.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? string.Empty : string.Empty;

    private static bool NonEmptyArray(JsonElement root, string name)
        => root.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Array && v.GetArrayLength() > 0;

    /// <summary>Last folder name of a Windows or Unix path ("C:\src\LlamaLauncher" -> "LlamaLauncher").</summary>
    internal static string ProjectName(string directory)
    {
        var d = directory.Trim().TrimEnd('/', '\\');
        if (d.Length == 0) return string.Empty;
        var cut = d.LastIndexOfAny(new[] { '/', '\\' });
        return cut >= 0 ? d[(cut + 1)..] : d;
    }

    public void Dispose()
    {
        _client.Dispose();
        _sendGate.Dispose();
    }
}
