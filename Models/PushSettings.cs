namespace LlamaLauncher.Models;

/// <summary>
/// Setup's "Push notifications" card: a Pushover account and which events are sent to it.
/// Saved in the app config as <c>Push</c>. The coding agents never see the Pushover keys:
/// their hooks and plugins only tell LlamaLauncher what happened, on this PC, and
/// LlamaLauncher decides whether to send it.
/// </summary>
public sealed class PushSettings
{
    /// <summary>Master switch. Off: nothing is sent and the agent listener is not started.</summary>
    public bool Enabled { get; set; }

    /// <summary>Pushover user (or group) key: 30 letters and digits, shown on the Pushover dashboard.</summary>
    public string UserKey { get; set; } = string.Empty;

    /// <summary>Pushover application API token (30 letters and digits) of an app created for LlamaLauncher.</summary>
    public string AppToken { get; set; } = string.Empty;

    /// <summary>Optional Pushover device name. Empty sends to every device on the account.</summary>
    public string Device { get; set; } = string.Empty;

    /// <summary>A coding agent is waiting for you: a permission prompt, a question, or an MCP form.</summary>
    public bool NotifyAgentWaiting { get; set; } = true;

    /// <summary>A coding agent finished its turn and is ready for your next prompt.</summary>
    public bool NotifyAgentDone { get; set; } = true;

    /// <summary>A coding agent's turn ended with an error.</summary>
    public bool NotifyAgentError { get; set; } = true;

    /// <summary>Include the start of the agent's last reply in "finished" notifications.</summary>
    public bool IncludeReplyPreview { get; set; } = true;

    /// <summary>A model finished loading and llama-server is ready for requests.</summary>
    public bool NotifyModelReady { get; set; }

    /// <summary>llama-server exited on its own (a crash, out of memory), not because you stopped it.</summary>
    public bool NotifyServerExited { get; set; } = true;

    /// <summary>Port LlamaLauncher listens on for events from the coding agents.</summary>
    public int ListenPort { get; set; } = DefaultListenPort;

    /// <summary>
    /// Address the coding agents use to reach this PC. Empty means 127.0.0.1, which works for
    /// agents running on Windows itself. Agents in WSL (NAT networking) need the PC's LAN address.
    /// </summary>
    public string AgentHost { get; set; } = string.Empty;

    /// <summary>
    /// Random secret in the hook URL, so other programs on the network can't send notifications
    /// through LlamaLauncher. Created on first use.
    /// </summary>
    public string ListenerSecret { get; set; } = string.Empty;

    public const int DefaultListenPort = 47_321;
}
