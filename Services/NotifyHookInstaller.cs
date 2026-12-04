using System;
using System.IO;
using System.Linq;
using System.Text.Json.Nodes;

namespace LlamaLauncher.Services;

/// <summary>Whether a coding agent is set up to tell LlamaLauncher about its events.</summary>
public enum HookState
{
    /// <summary>No LlamaLauncher hook or plugin.</summary>
    NotInstalled,
    /// <summary>Installed and pointing at the current address.</summary>
    Installed,
    /// <summary>Installed, but for an older address, port or secret: install again.</summary>
    Outdated,
    /// <summary>The config file could not be read.</summary>
    Unknown
}

/// <summary>
/// Installs and removes the small pieces that let the coding agents report "waiting for you",
/// "finished" and "error" to LlamaLauncher:
/// <list type="bullet">
/// <item>Claude Code: HTTP hooks (Notification, Stop, StopFailure) in settings.json. Claude Code
/// posts the hook's JSON to LlamaLauncher; a failed post never blocks Claude.</item>
/// <item>OpenCode and Kilo: a plugin file, <c>llamalauncher-notify.js</c>, in the plugins folder
/// beside the config, which the agent loads at start-up.</item>
/// </list>
/// Only entries LlamaLauncher wrote (recognised by the <c>/llamalauncher/</c> URL or the plugin
/// file's first line) are ever changed or removed.
/// </summary>
public static class NotifyHookInstaller
{
    public readonly record struct Result(bool Changed, string Message);

    public const string PluginFileName = "llamalauncher-notify.js";
    private const string PluginMarker = "// Written by LlamaLauncher (llamalauncher-notify).";
    private const string UrlMarker = "// llamalauncher-url: ";

    /// <summary>Claude Code hook events LlamaLauncher listens to.</summary>
    public static readonly string[] ClaudeEvents = ["Notification", "Stop", "StopFailure"];

    private const string ClaudeSchema = "https://json.schemastore.org/claude-code-settings.json";
    private const string ClaudeLabel = "Claude Code settings";

    // ---- Claude Code -----------------------------------------------------------------

    public static HookState ClaudeState(string settingsPath, string url)
    {
        if (string.IsNullOrWhiteSpace(settingsPath) || !File.Exists(settingsPath)) return HookState.NotInstalled;
        if (!AgentConfigFile.TryLoad(settingsPath, ClaudeSchema, ClaudeLabel, out var root, out _, out _, out _))
            return HookState.Unknown;

        var found = 0;
        var current = 0;
        foreach (var name in ClaudeEvents)
        {
            foreach (var hook in OurClaudeHooks(root, name))
            {
                found++;
                if (string.Equals(UrlOf(hook), url, StringComparison.Ordinal)) { current++; break; }
            }
        }
        if (found == 0) return HookState.NotInstalled;
        return current == ClaudeEvents.Length ? HookState.Installed : HookState.Outdated;
    }

    /// <summary>Adds (or re-points) LlamaLauncher's HTTP hook on each of <see cref="ClaudeEvents"/>.</summary>
    public static Result InstallClaude(string settingsPath, string url)
    {
        if (string.IsNullOrWhiteSpace(settingsPath))
            return new Result(false, "Claude Code settings path not set; skipped.");
        if (!AgentConfigFile.TryLoad(settingsPath, ClaudeSchema, ClaudeLabel,
                out var root, out _, out var hadComments, out var error))
            return new Result(false, error);

        if (root["hooks"] is not JsonObject hooks)
        {
            if (root["hooks"] is not null)
                return new Result(false, "\"hooks\" in Claude Code's settings.json is not an object; not touching it.");
            hooks = new JsonObject();
            root["hooks"] = hooks;
        }

        foreach (var name in ClaudeEvents)
        {
            if (hooks[name] is not JsonArray groups)
            {
                if (hooks[name] is not null)
                    return new Result(false, $"hooks.{name} in Claude Code's settings.json is not a list; not touching it.");
                groups = new JsonArray();
                hooks[name] = groups;
            }
            RemoveOurs(groups);
            groups.Add(new JsonObject
            {
                ["hooks"] = new JsonArray
                {
                    new JsonObject
                    {
                        ["type"] = "http",
                        ["url"] = url,
                        // Seconds. LlamaLauncher answers at once; this only bounds a hung connection.
                        ["timeout"] = 5
                    }
                }
            });
        }

        if (!AgentConfigFile.TrySave(settingsPath, root, ClaudeLabel, out var backupNote, out error))
            return new Result(false, error);
        return new Result(true,
            $"Claude Code: notification hooks added ({string.Join(", ", ClaudeEvents)}) in {settingsPath}{backupNote}" +
            AgentConfigFile.CommentsNote(settingsPath, hadComments) + ".");
    }

    /// <summary>Removes only LlamaLauncher's hooks; any other hooks are kept.</summary>
    public static Result RemoveClaude(string settingsPath)
    {
        if (string.IsNullOrWhiteSpace(settingsPath) || !File.Exists(settingsPath))
            return new Result(false, "Claude Code: no settings file; nothing to remove.");
        if (!AgentConfigFile.TryLoad(settingsPath, ClaudeSchema, ClaudeLabel,
                out var root, out _, out var hadComments, out var error))
            return new Result(false, error);
        if (root["hooks"] is not JsonObject hooks)
            return new Result(false, "Claude Code: no LlamaLauncher hooks to remove.");

        var removed = 0;
        foreach (var name in ClaudeEvents)
        {
            if (hooks[name] is not JsonArray groups) continue;
            removed += RemoveOurs(groups);
            if (groups.Count == 0) hooks.Remove(name);
        }
        if (removed == 0)
            return new Result(false, "Claude Code: no LlamaLauncher hooks to remove.");
        if (hooks.Count == 0) root.Remove("hooks");

        if (!AgentConfigFile.TrySave(settingsPath, root, ClaudeLabel, out _, out error))
            return new Result(false, error);
        return new Result(true, $"Claude Code: removed {removed} LlamaLauncher hook(s) from {settingsPath}" +
                                AgentConfigFile.CommentsNote(settingsPath, hadComments) + ".");
    }

    private static System.Collections.Generic.IEnumerable<JsonObject> OurClaudeHooks(JsonObject root, string eventName)
    {
        if (root["hooks"] is not JsonObject hooks || hooks[eventName] is not JsonArray groups) yield break;
        foreach (var group in groups.OfType<JsonObject>())
            if (group["hooks"] is JsonArray list)
                foreach (var hook in list.OfType<JsonObject>())
                    if (IsOurs(hook)) yield return hook;
    }

    private static bool IsOurs(JsonObject hook)
        => hook["type"] is JsonValue t && t.TryGetValue<string>(out var type) && type == "http" &&
           UrlOf(hook).Contains(AgentEventListener.PathPrefix, StringComparison.Ordinal);

    private static string UrlOf(JsonObject hook)
        => hook["url"] is JsonValue u && u.TryGetValue<string>(out var url) ? url : string.Empty;

    /// <summary>Removes our hook entries from a matcher-group list; drops groups left empty. Returns how many were removed.</summary>
    private static int RemoveOurs(JsonArray groups)
    {
        var removed = 0;
        for (var i = groups.Count - 1; i >= 0; i--)
        {
            if (groups[i] is not JsonObject group || group["hooks"] is not JsonArray list) continue;
            for (var j = list.Count - 1; j >= 0; j--)
            {
                if (list[j] is JsonObject hook && IsOurs(hook))
                {
                    list.RemoveAt(j);
                    removed++;
                }
            }
            if (list.Count == 0) groups.RemoveAt(i);
        }
        return removed;
    }

    // ---- OpenCode and Kilo plugin ------------------------------------------------------

    /// <summary>
    /// The plugins folder the agent auto-loads for the config at <paramref name="configPath"/>:
    /// beside a config in a config folder (~/.config/opencode, ~/.config/kilo, a project's
    /// .opencode or .kilo, or KILO_CONFIG_DIR), or in .opencode / .kilo beside a project-root config.
    /// </summary>
    public static string PluginFolder(string configPath, string agentFolderName)
    {
        var dir = Path.GetDirectoryName(Path.GetFullPath(configPath)) ?? ".";
        var name = Path.GetFileName(dir.TrimEnd('/', '\\'));
        var isConfigDir =
            string.Equals(name, agentFolderName, StringComparison.OrdinalIgnoreCase) ||
            string.Equals(name, "." + agentFolderName, StringComparison.OrdinalIgnoreCase) ||
            (agentFolderName == "kilo" && IsSamePath(dir, Environment.GetEnvironmentVariable("KILO_CONFIG_DIR"))) ||
            (agentFolderName == "opencode" && IsSamePath(dir, Environment.GetEnvironmentVariable("OPENCODE_CONFIG_DIR")));
        return isConfigDir
            ? Path.Combine(dir, "plugins")
            : Path.Combine(dir, "." + agentFolderName, "plugins");
    }

    private static bool IsSamePath(string a, string? b)
    {
        if (string.IsNullOrWhiteSpace(b)) return false;
        try
        {
            return string.Equals(Path.GetFullPath(a).TrimEnd('/', '\\'), Path.GetFullPath(b).TrimEnd('/', '\\'),
                OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return false;
        }
    }

    public static HookState PluginState(string configPath, string agentFolderName, string url)
    {
        if (string.IsNullOrWhiteSpace(configPath)) return HookState.NotInstalled;
        try
        {
            var file = Path.Combine(PluginFolder(configPath, agentFolderName), PluginFileName);
            if (!File.Exists(file)) return HookState.NotInstalled;
            var text = File.ReadAllText(file);
            if (!text.StartsWith(PluginMarker, StringComparison.Ordinal)) return HookState.Unknown;
            return text.Contains(UrlMarker + url + "\n", StringComparison.Ordinal) ? HookState.Installed : HookState.Outdated;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return HookState.Unknown;
        }
    }

    public static Result InstallPlugin(string agentName, string configPath, string agentFolderName, string url)
    {
        if (string.IsNullOrWhiteSpace(configPath))
            return new Result(false, $"{agentName}: config path not set; skipped.");
        try
        {
            var folder = PluginFolder(configPath, agentFolderName);
            var file = Path.Combine(folder, PluginFileName);
            if (File.Exists(file) && !File.ReadAllText(file).StartsWith(PluginMarker, StringComparison.Ordinal))
                return new Result(false, $"{agentName}: {file} exists and wasn't written by LlamaLauncher; not touching it.");

            AtomicFile.WriteAllText(file, PluginSource(url));
            return new Result(true, $"{agentName}: notification plugin written to {file}. Restart {agentName} to load it.");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return new Result(false, $"{agentName}: could not write the notification plugin: {ex.Message}");
        }
    }

    public static Result RemovePlugin(string agentName, string configPath, string agentFolderName)
    {
        if (string.IsNullOrWhiteSpace(configPath))
            return new Result(false, $"{agentName}: config path not set; nothing to remove.");
        try
        {
            var file = Path.Combine(PluginFolder(configPath, agentFolderName), PluginFileName);
            if (!File.Exists(file))
                return new Result(false, $"{agentName}: no notification plugin to remove.");
            if (!File.ReadAllText(file).StartsWith(PluginMarker, StringComparison.Ordinal))
                return new Result(false, $"{agentName}: {file} wasn't written by LlamaLauncher; left as is.");
            File.Delete(file);
            return new Result(true, $"{agentName}: removed {file}. Restart {agentName} to unload it.");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return new Result(false, $"{agentName}: could not remove the notification plugin: {ex.Message}");
        }
    }

    /// <summary>
    /// The plugin. Plain JavaScript with no imports, so the agent doesn't install anything for it.
    /// It default-exports both plugin shapes: <c>id</c> + <c>setup(ctx)</c> (OpenCode 2.x, events
    /// from <c>ctx.event.subscribe</c>, payload in <c>event.data</c>) and <c>server()</c> returning an
    /// <c>event</c> hook (OpenCode 1.x and Kilo, payload in <c>event.properties</c>).
    /// <para>
    /// Like Claude Code, a permission prompt, question or form is only reported when it is still
    /// open after 6 seconds, so answering at the keyboard sends nothing. "Finished" waits until no
    /// session is busy, so a sub-agent finishing inside a bigger task doesn't count.
    /// </para>
    /// </summary>
    internal static string PluginSource(string url)
    {
        var jsUrl = System.Text.Json.JsonSerializer.Serialize(url);
        return PluginMarker + "\n" +
               "// Sends coding-agent events to LlamaLauncher, which pushes the ones picked in its Setup to your phone.\n" +
               "// LlamaLauncher rewrites or deletes this file from Setup -> Push notifications; edits here are lost.\n" +
               UrlMarker + url + "\n" +
               "const LL_URL = " + jsUrl + ";\n" +
               PluginBody;
    }

    private const string PluginBody = """
const WAIT_MS = 6000;
const DONE_MS = 1500;

function createNotifier(directory) {
  const children = new Set();
  const busy = new Set();
  const waiting = new Map();
  const doneTimers = new Map();
  const roles = new Map();
  const lastReply = new Map();

  const post = (body) => {
    try {
      const init = {
        method: "POST",
        headers: { "content-type": "application/json" },
        body: JSON.stringify({ ...body, directory: directory || "" }),
      };
      if (typeof AbortSignal !== "undefined" && AbortSignal.timeout) init.signal = AbortSignal.timeout(3000);
      fetch(LL_URL, init).catch(() => {});
    } catch {}
  };

  const text = (v) => (typeof v === "string" ? v : "");

  const waitFor = (id, sessionID, message) => {
    if (sessionID && children.has(sessionID)) return;
    const key = id || sessionID || String(Date.now());
    clearTimeout(waiting.get(key));
    waiting.set(key, setTimeout(() => {
      waiting.delete(key);
      post({ kind: "waiting", session: sessionID || "", message: message || "" });
    }, WAIT_MS));
  };

  const answered = (id) => {
    if (!id || !waiting.has(id)) return;
    clearTimeout(waiting.get(id));
    waiting.delete(id);
  };

  const finished = (sessionID) => {
    if (!sessionID) return;
    busy.delete(sessionID);
    if (children.has(sessionID)) return;
    clearTimeout(doneTimers.get(sessionID));
    doneTimers.set(sessionID, setTimeout(() => {
      doneTimers.delete(sessionID);
      if (busy.size > 0) return;
      post({ kind: "done", session: sessionID, reply: lastReply.get(sessionID) || "" });
      lastReply.delete(sessionID);
    }, DONE_MS));
  };

  const working = (sessionID) => {
    if (!sessionID) return;
    busy.add(sessionID);
    clearTimeout(doneTimers.get(sessionID));
    doneTimers.delete(sessionID);
  };

  return (event) => {
    if (!event || typeof event.type !== "string") return;
    const p = event.properties || event.data || {};
    switch (event.type) {
      case "session.created":
      case "session.updated": {
        const info = p.info || p;
        const id = info.id || info.sessionID;
        if (id && info.parentID) children.add(id);
        return;
      }
      case "session.status": {
        const type = p.status && p.status.type;
        if (type === "idle") finished(p.sessionID);
        else if (type) working(p.sessionID);
        return;
      }
      case "session.idle":
        finished(p.sessionID);
        return;
      case "message.updated": {
        const info = p.info || {};
        if (info.id && info.role) roles.set(info.id, info.role);
        return;
      }
      case "message.part.updated": {
        const part = p.part || {};
        if (part.type === "text" && part.sessionID && roles.get(part.messageID) === "assistant" && text(part.text))
          lastReply.set(part.sessionID, part.text);
        return;
      }
      case "session.text.ended":
        if (p.sessionID && text(p.text)) lastReply.set(p.sessionID, p.text);
        return;
      case "session.error":
      case "session.execution.failed": {
        if (p.sessionID && children.has(p.sessionID)) return;
        const err = p.error || {};
        if (err.name === "MessageAbortedError") return;
        const message = text(err.message) || text(err.data && err.data.message) || text(err.name) || text(err.type);
        post({ kind: "error", session: p.sessionID || "", message });
        return;
      }
      case "permission.asked":
      case "permission.updated": {
        const what = text(p.permission) || text(p.action) || text(p.type);
        const list = p.patterns || p.resources || p.pattern;
        const target = Array.isArray(list) ? list.join(", ") : text(list);
        const message = text(p.message) || text(p.title) ||
          ("Permission needed" + (what ? ": " + what : "") + (target ? " " + target : ""));
        waitFor(p.id, p.sessionID, message);
        return;
      }
      case "permission.replied":
        answered(p.requestID || p.permissionID || p.id);
        return;
      case "question.asked": {
        const q = Array.isArray(p.questions) ? p.questions[0] : undefined;
        waitFor(p.id, p.sessionID, (q && (text(q.question) || text(q.header))) || "A question is waiting for you.");
        return;
      }
      case "question.replied":
      case "question.rejected":
        answered(p.requestID || p.id);
        return;
      case "form.created": {
        const form = p.form || {};
        waitFor(form.id, form.sessionID, text(form.title) || "A form is waiting for you.");
        return;
      }
      case "form.replied":
      case "form.cancelled":
        answered(p.id || (p.form && p.form.id));
        return;
    }
  };
}

export default {
  id: "llamalauncher-notify",
  async setup(ctx) {
    const handle = createNotifier(ctx && ctx.location && ctx.location.directory);
    const controller = new AbortController();
    (async () => {
      try {
        for await (const event of ctx.event.subscribe({ signal: controller.signal })) handle(event);
      } catch {}
    })();
    return () => controller.abort();
  },
  async server(input) {
    const handle = createNotifier(input && input.directory);
    return { event: async ({ event }) => handle(event) };
  },
};

""";
}
