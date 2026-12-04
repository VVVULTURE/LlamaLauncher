using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Threading.Tasks;
using LlamaLauncher.Models;
using LlamaLauncher.Mvvm;
using LlamaLauncher.Services;

namespace LlamaLauncher.ViewModels;

/// <summary>
/// Setup's "Push notifications" card: a Pushover account, which events to send, and the hooks
/// that let the coding agents report "waiting for you", "finished" and "error".
/// </summary>
public sealed partial class MainViewModel
{
    /// <summary>Where a Pushover application (and its API token) is created.</summary>
    public const string PushoverNewAppPage = "https://pushover.net/apps/build";

    /// <summary>The Pushover dashboard, which shows the user key.</summary>
    public const string PushoverDashboard = "https://pushover.net/";

    private PushNotifier? _push;
    private PushNotifier Push => _push ??= CreateNotifier();

    private AgentEventListener? _agentListener;
    private string _listenerSignature = string.Empty;
    private string _pushSecret = string.Empty;

    /// <summary>Lets tests send through a fake Pushover.</summary>
    internal void UsePushNotifier(PushNotifier notifier)
    {
        _push = notifier;
        notifier.Log = line => Dispatch(() => AppendLog(line));
        notifier.Configure(BuildPushSettings());
    }

    private PushNotifier CreateNotifier()
    {
        var notifier = new PushNotifier { Log = line => Dispatch(() => AppendLog(line)) };
        notifier.Configure(BuildPushSettings());
        return notifier;
    }

    public RelayCommand SendTestPushCommand { get; private set; } = null!;
    public RelayCommand CheckPushKeysCommand { get; private set; } = null!;
    public RelayCommand InstallPushHooksCommand { get; private set; } = null!;
    public RelayCommand RemovePushHooksCommand { get; private set; } = null!;
    public RelayCommand OpenPushoverAppPageCommand { get; private set; } = null!;
    public RelayCommand OpenPushoverDashboardCommand { get; private set; } = null!;

    private void InitializePushCommands()
    {
        SendTestPushCommand = new RelayCommand(_ => _ = SendTestPushAsync(), _ => PushEnabled && !PushBusy);
        CheckPushKeysCommand = new RelayCommand(_ => _ = CheckPushKeysAsync(), _ => PushEnabled && !PushBusy);
        InstallPushHooksCommand = new RelayCommand(_ => _ = InstallPushHooksAsync(), _ => PushEnabled && HasPushHookTargets);
        RemovePushHooksCommand = new RelayCommand(_ => RemovePushHooks(), _ => HasPushHookTargets);
        OpenPushoverAppPageCommand = new RelayCommand(_ => OpenUrl(PushoverNewAppPage));
        OpenPushoverDashboardCommand = new RelayCommand(_ => OpenUrl(PushoverDashboard));
        Telemetry.PropertyChanged += OnTelemetryPhaseForPush;
    }

    // ---- Bound state -----------------------------------------------------------------------

    private bool _pushEnabled;
    /// <summary>The Setup switch: only when on does Setup ask for the Pushover keys and anything get sent.</summary>
    public bool PushEnabled
    {
        get => _pushEnabled;
        set
        {
            if (SetProperty(ref _pushEnabled, value))
            {
                RaisePushCommands();
                RefreshPushHookStatus();
            }
        }
    }

    private string _pushUserKey = string.Empty;
    public string PushUserKey { get => _pushUserKey; set { if (SetProperty(ref _pushUserKey, value)) OnPushKeysChanged(); } }

    private string _pushAppToken = string.Empty;
    public string PushAppToken { get => _pushAppToken; set { if (SetProperty(ref _pushAppToken, value)) OnPushKeysChanged(); } }

    private string _pushDevice = string.Empty;
    /// <summary>Optional device name; empty sends to all of the account's devices.</summary>
    public string PushDevice { get => _pushDevice; set { if (SetProperty(ref _pushDevice, value)) OnPushKeysChanged(); } }

    private bool _pushAgentWaiting = true;
    public bool PushAgentWaiting { get => _pushAgentWaiting; set => SetProperty(ref _pushAgentWaiting, value); }

    private bool _pushAgentDone = true;
    public bool PushAgentDone { get => _pushAgentDone; set => SetProperty(ref _pushAgentDone, value); }

    private bool _pushAgentError = true;
    public bool PushAgentError { get => _pushAgentError; set => SetProperty(ref _pushAgentError, value); }

    private bool _pushIncludeReply = true;
    public bool PushIncludeReply { get => _pushIncludeReply; set => SetProperty(ref _pushIncludeReply, value); }

    private bool _pushModelReady;
    public bool PushModelReady { get => _pushModelReady; set => SetProperty(ref _pushModelReady, value); }

    private bool _pushServerExited = true;
    public bool PushServerExited { get => _pushServerExited; set => SetProperty(ref _pushServerExited, value); }

    private string _pushPortText = PushSettings.DefaultListenPort.ToString(CultureInfo.InvariantCulture);
    /// <summary>Port the agents' hooks post to, as typed in Setup.</summary>
    public string PushPortText
    {
        get => _pushPortText;
        set { if (SetProperty(ref _pushPortText, value)) RefreshPushHookStatus(); }
    }

    private string _pushAgentHost = string.Empty;
    /// <summary>Address the agents use to reach this PC; blank is 127.0.0.1.</summary>
    public string PushAgentHost
    {
        get => _pushAgentHost;
        set { if (SetProperty(ref _pushAgentHost, value)) RefreshPushHookStatus(); }
    }

    private bool _pushBusy;
    public bool PushBusy { get => _pushBusy; private set { if (SetProperty(ref _pushBusy, value)) RaisePushCommands(); } }

    private string _pushKeyProblem = string.Empty;
    /// <summary>What is wrong with the typed keys, or empty.</summary>
    public string PushKeyProblem { get => _pushKeyProblem; private set => SetProperty(ref _pushKeyProblem, value); }

    private string _pushResult = string.Empty;
    /// <summary>Result of the last test, key check or hook install.</summary>
    public string PushResult { get => _pushResult; private set => SetProperty(ref _pushResult, value); }

    private string _pushListenerStatus = string.Empty;
    /// <summary>Whether LlamaLauncher is listening for the agents' events, and where.</summary>
    public string PushListenerStatus { get => _pushListenerStatus; private set => SetProperty(ref _pushListenerStatus, value); }

    private string _pushHookStatus = string.Empty;
    /// <summary>One line per picked agent: whether its hook or plugin is installed.</summary>
    public string PushHookStatus { get => _pushHookStatus; private set => SetProperty(ref _pushHookStatus, value); }

    private string _pushNetworkNote = string.Empty;
    /// <summary>Warning when an agent runs in WSL but the hooks point at 127.0.0.1.</summary>
    public string PushNetworkNote { get => _pushNetworkNote; private set => SetProperty(ref _pushNetworkNote, value); }

    /// <summary>At least one picked agent has a config path to put a hook in.</summary>
    public bool HasPushHookTargets => ClaudeCodeReady || OpenCodeReady || KiloReady;

    private int PushPort =>
        int.TryParse(PushPortText.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var port) && port is >= 1024 and <= 65535
            ? port
            : PushSettings.DefaultListenPort;

    /// <summary>The URL an agent's hook posts to.</summary>
    internal string PushHookUrl(string source)
        => AgentEventListener.UrlFor(PushAgentHost, PushPort, EnsurePushSecret(), source);

    private string EnsurePushSecret()
    {
        if (string.IsNullOrEmpty(_pushSecret))
            _pushSecret = Convert.ToHexString(RandomNumberGenerator.GetBytes(16)).ToLowerInvariant();
        return _pushSecret;
    }

    // ---- Load / save -----------------------------------------------------------------------

    private void LoadPushSettings()
    {
        var p = _config.Push;
        _pushSecret = p.ListenerSecret;
        PushUserKey = p.UserKey;
        PushAppToken = p.AppToken;
        PushDevice = p.Device;
        PushAgentWaiting = p.NotifyAgentWaiting;
        PushAgentDone = p.NotifyAgentDone;
        PushAgentError = p.NotifyAgentError;
        PushIncludeReply = p.IncludeReplyPreview;
        PushModelReady = p.NotifyModelReady;
        PushServerExited = p.NotifyServerExited;
        PushPortText = p.ListenPort.ToString(CultureInfo.InvariantCulture);
        PushAgentHost = p.AgentHost;
        PushEnabled = p.Enabled;
        ApplyPushSettings();
    }

    private PushSettings BuildPushSettings() => new()
    {
        Enabled = PushEnabled,
        UserKey = PushUserKey.Trim(),
        AppToken = PushAppToken.Trim(),
        Device = PushDevice.Trim(),
        NotifyAgentWaiting = PushAgentWaiting,
        NotifyAgentDone = PushAgentDone,
        NotifyAgentError = PushAgentError,
        IncludeReplyPreview = PushIncludeReply,
        NotifyModelReady = PushModelReady,
        NotifyServerExited = PushServerExited,
        ListenPort = PushPort,
        AgentHost = PushAgentHost.Trim(),
        ListenerSecret = _pushSecret
    };

    private void SavePushSettings()
    {
        if (PushEnabled) EnsurePushSecret();
        _config.Push = BuildPushSettings();
        ApplyPushSettings();
    }

    /// <summary>Hands the settings to the notifier and starts, restarts or stops the agent listener.</summary>
    private void ApplyPushSettings()
    {
        Push.Configure(BuildPushSettings());

        var wantListener = PushEnabled && (PushAgentWaiting || PushAgentDone || PushAgentError);
        var signature = wantListener ? $"{PushPort}|{PushAgentHost.Trim()}|{EnsurePushSecret()}" : string.Empty;
        if (signature == _listenerSignature && (_agentListener is not null || !wantListener))
        {
            RefreshPushHookStatus();
            return;
        }

        StopAgentListener();
        _listenerSignature = signature;
        if (!wantListener)
        {
            PushListenerStatus = PushEnabled
                ? "Not listening for coding agents: no agent event is ticked."
                : string.Empty;
            RefreshPushHookStatus();
            return;
        }

        var warnings = new List<string>();
        try
        {
            var listener = AgentEventListener.Start(PushPort, EnsurePushSecret(),
                AgentEventListener.BindAddressesFor(PushAgentHost), warnings);
            listener.Received += OnAgentEvent;
            _agentListener = listener;
            var where = string.Join(", ", listener.Addresses.Select(a => $"{a}:{listener.Port}"));
            PushListenerStatus = $"Listening for coding-agent events on {where}." +
                                 (warnings.Count > 0 ? " Not on: " + string.Join("; ", warnings) + "." : string.Empty);
        }
        catch (SocketException ex)
        {
            _listenerSignature = string.Empty; // try again on the next save
            PushListenerStatus = $"Could not listen on port {PushPort} ({ex.Message}). Pick another port.";
            AppendLog("Push notifications: " + PushListenerStatus);
        }
        RefreshPushHookStatus();
    }

    private void StopAgentListener()
    {
        if (_agentListener is null) return;
        _agentListener.Received -= OnAgentEvent;
        _agentListener.Dispose();
        _agentListener = null;
    }

    private void ShutdownPush()
    {
        StopAgentListener();
        _push?.Dispose();
        _push = null;
    }

    // ---- Events ----------------------------------------------------------------------------

    /// <summary>From the listener (thread pool): an agent's hook or plugin reported something.</summary>
    private void OnAgentEvent(string source, string body)
    {
        var e = PushNotifier.FromSource(source, body);
        if (e is null) return;
        FirePush(e);
    }

    private void FirePush(PushEvent e)
    {
        _ = Task.Run(async () =>
        {
            var result = await Push.NotifyAsync(e).ConfigureAwait(false);
            if (result.Ok)
                Dispatch(() => AppendLog("Push sent: " + PushNotifier.Format(e, includeReply: false).Title));
        });
    }

    /// <summary>Called by the server's Exited handler: llama-server stopped without being asked to.</summary>
    private void NotifyServerExited(string? profile, int code)
    {
        var what = profile is null ? "llama-server" : $"\"{profile}\"";
        FirePush(new PushEvent(PushEventKind.ServerExited, string.Empty,
            $"{what} exited with code {code}. The server output in LlamaLauncher shows why.", Session: profile ?? string.Empty));
    }

    private ServerPhase _pushLastPhase = ServerPhase.Stopped;
    private DateTime _pushLoadStartedUtc;

    /// <summary>Loading -> anything but Stopped means the model is in memory and serving.</summary>
    private void OnTelemetryPhaseForPush(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName != nameof(TelemetryViewModel.Phase)) return;
        var phase = Telemetry.Phase;
        var previous = _pushLastPhase;
        _pushLastPhase = phase;

        if (phase == ServerPhase.Loading && previous != ServerPhase.Loading)
            _pushLoadStartedUtc = DateTime.UtcNow;
        else if (previous == ServerPhase.Loading && phase != ServerPhase.Stopped && _runningProfile is { } profile)
        {
            var seconds = (DateTime.UtcNow - _pushLoadStartedUtc).TotalSeconds;
            var took = seconds is > 0 and < 3600 ? $" after {seconds:0} s" : string.Empty;
            FirePush(new PushEvent(PushEventKind.ModelReady, string.Empty,
                $"\"{profile}\" is loaded and ready{took}.", Session: profile));
        }
    }

    // ---- Commands --------------------------------------------------------------------------

    private void OnPushKeysChanged()
    {
        var problems = new List<string>();
        if (PushUserKey.Trim().Length > 0 && PushoverClient.CheckKeyShape(PushUserKey, "The user key") is { } u) problems.Add(u);
        if (PushAppToken.Trim().Length > 0 && PushoverClient.CheckKeyShape(PushAppToken, "The application token") is { } t) problems.Add(t);
        if (PushoverClient.CheckDeviceShape(PushDevice) is { } d) problems.Add(d);
        PushKeyProblem = string.Join(" ", problems);
    }

    private string? MissingKeys()
    {
        return PushoverClient.CheckKeyShape(PushUserKey, "The user key")
               ?? PushoverClient.CheckKeyShape(PushAppToken, "The application token")
               ?? PushoverClient.CheckDeviceShape(PushDevice);
    }

    private async Task SendTestPushAsync()
    {
        if (MissingKeys() is { } problem)
        {
            PushResult = problem;
            return;
        }

        PushBusy = true;
        try
        {
            Push.Configure(BuildPushSettings());
            var result = await Push.NotifyAsync(new PushEvent(PushEventKind.Test, string.Empty,
                $"Push notifications from LlamaLauncher on {Environment.MachineName} are working."));
            PushResult = result.Ok ? "Test sent. " + result.Message.Replace("Sent.", string.Empty).Trim() : result.Message;
        }
        catch (Exception ex)
        {
            PushResult = "Test failed: " + ex.Message;
        }
        finally
        {
            PushBusy = false;
        }
    }

    private async Task CheckPushKeysAsync()
    {
        if (MissingKeys() is { } problem)
        {
            PushResult = problem;
            return;
        }

        PushBusy = true;
        try
        {
            using var client = new PushoverClient();
            var result = await client.ValidateAsync(PushAppToken, PushUserKey, PushDevice);
            PushResult = result.Message;
        }
        catch (Exception ex)
        {
            PushResult = "Check failed: " + ex.Message;
        }
        finally
        {
            PushBusy = false;
        }
    }

    /// <summary>Adds the hook (Claude Code) or plugin (OpenCode, Kilo) to each picked agent, after the usual preview.</summary>
    private async Task InstallPushHooksAsync()
    {
        try
        {
            if (PushEnabled) EnsurePushSecret();
            PersistSettings(); // the listener must be on the address the hooks will use

            var files = new List<string>();
            if (ClaudeCodeReady) files.Add(ClaudeCodePath);
            if (OpenCodeReady) files.Add(System.IO.Path.Combine(NotifyHookInstaller.PluginFolder(OpenCodePath, "opencode"), NotifyHookInstaller.PluginFileName));
            if (KiloReady) files.Add(System.IO.Path.Combine(NotifyHookInstaller.PluginFolder(KiloPath, "kilo"), NotifyHookInstaller.PluginFileName));
            if (files.Count == 0)
            {
                PushResult = "Pick a coding agent and set its config path first.";
                return;
            }

            var summary = "Push notifications: the agents tell LlamaLauncher when they wait for you, finish, or hit an error.\n" +
                          $"They post to {PushHookUrl("<agent>").Replace(EnsurePushSecret(), "<secret>")}.\n" +
                          "Claude Code gets HTTP hooks (Notification, Stop, StopFailure); OpenCode and Kilo get a small plugin file.";
            var proceed = ConfirmConfigSync is null || await ConfirmConfigSync(string.Join("\n", files), summary);
            if (!proceed)
            {
                PushResult = "Not installed (declined).";
                return;
            }

            var lines = new List<string>();
            if (ClaudeCodeReady)
                lines.Add(NotifyHookInstaller.InstallClaude(ClaudeCodePath, PushHookUrl("claude")).Message);
            if (OpenCodeReady)
                lines.Add(NotifyHookInstaller.InstallPlugin("OpenCode", OpenCodePath, "opencode", PushHookUrl("opencode")).Message);
            if (KiloReady)
                lines.Add(NotifyHookInstaller.InstallPlugin("Kilo", KiloPath, "kilo", PushHookUrl("kilo")).Message);

            foreach (var line in lines) AppendLog(line);
            PushResult = string.Join("\n", lines);
        }
        catch (Exception ex)
        {
            // async void path via the command: never let it escape.
            PushResult = "Install failed: " + ex.Message;
        }
        RefreshPushHookStatus();
    }

    private void RemovePushHooks()
    {
        var lines = new List<string>();
        if (ClaudeCodeReady) lines.Add(NotifyHookInstaller.RemoveClaude(ClaudeCodePath).Message);
        if (OpenCodeReady) lines.Add(NotifyHookInstaller.RemovePlugin("OpenCode", OpenCodePath, "opencode").Message);
        if (KiloReady) lines.Add(NotifyHookInstaller.RemovePlugin("Kilo", KiloPath, "kilo").Message);
        foreach (var line in lines) AppendLog(line);
        PushResult = string.Join("\n", lines);
        RefreshPushHookStatus();
    }

    private void RaisePushCommands()
    {
        SendTestPushCommand?.RaiseCanExecuteChanged();
        CheckPushKeysCommand?.RaiseCanExecuteChanged();
        InstallPushHooksCommand?.RaiseCanExecuteChanged();
        RemovePushHooksCommand?.RaiseCanExecuteChanged();
    }

    /// <summary>Re-reads each picked agent's config to show whether its hook is in place.</summary>
    public void RefreshPushHookStatus()
    {
        OnPropertyChanged(nameof(HasPushHookTargets));
        RaisePushCommands();

        var lines = new List<string>();
        if (ClaudeCodeReady)
            lines.Add("Claude Code: " + Describe(NotifyHookInstaller.ClaudeState(ClaudeCodePath, PushHookUrl("claude")), "hooks"));
        if (OpenCodeReady)
            lines.Add("OpenCode: " + Describe(NotifyHookInstaller.PluginState(OpenCodePath, "opencode", PushHookUrl("opencode")), "plugin"));
        if (KiloReady)
            lines.Add("Kilo: " + Describe(NotifyHookInstaller.PluginState(KiloPath, "kilo", PushHookUrl("kilo")), "plugin"));
        PushHookStatus = lines.Count == 0
            ? "No coding agent with a config path is picked, so only LlamaLauncher's own events can be sent."
            : string.Join("\n", lines);

        var host = PushAgentHost.Trim();
        var loopback = host.Length == 0 || host == "localhost" ||
                       (IPAddress.TryParse(host.Trim('[', ']'), out var ip) && IPAddress.IsLoopback(ip));
        var wsl = (ClaudeCodeReady && KiloSyncService.RunsInWsl(ClaudeCodePath)) ||
                  (OpenCodeReady && KiloSyncService.RunsInWsl(OpenCodePath)) ||
                  (KiloReady && KiloSyncService.RunsInWsl(KiloPath));
        PushNetworkNote = wsl && loopback
            ? "An agent's config is inside WSL. With WSL's NAT networking it can't reach 127.0.0.1 on Windows: " +
              "enter this PC's LAN address (the one WSL uses for llama-server) and allow the port through Windows Firewall."
            : string.Empty;

        static string Describe(HookState state, string what) => state switch
        {
            HookState.Installed => $"{what} installed",
            HookState.Outdated => $"{what} installed for an old address or port; press Install again",
            HookState.Unknown => "couldn't read its config",
            _ => $"{what} not installed"
        };
    }
}
