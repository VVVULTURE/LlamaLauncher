using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using LlamaLauncher.Models;
using LlamaLauncher.Services;

namespace LlamaLauncher.ViewModels;

/// <summary>
/// Which coding agents (OpenCode, Claude Code, Kilo) this machine uses. Only the ones picked
/// in Setup show a config path there, a status row on the main window, and a tick box in the
/// "Update coding agents?" dialog when a model loads.
/// </summary>
public sealed partial class MainViewModel
{
    private bool _useOpenCode;
    /// <summary>OpenCode is picked in Setup: its opencode.json path is asked for and kept in sync.</summary>
    public bool UseOpenCode
    {
        get => _useOpenCode;
        set { if (SetProperty(ref _useOpenCode, value)) OnAgentSelectionChanged(); }
    }

    private bool _useClaudeCode;
    /// <summary>Claude Code is picked in Setup: its settings.json path is asked for and kept in sync.</summary>
    public bool UseClaudeCode
    {
        get => _useClaudeCode;
        set { if (SetProperty(ref _useClaudeCode, value)) OnAgentSelectionChanged(); }
    }

    private bool _useKilo;
    /// <summary>Kilo is picked in Setup: its kilo.json path is asked for and kept in sync.</summary>
    public bool UseKilo
    {
        get => _useKilo;
        set { if (SetProperty(ref _useKilo, value)) OnAgentSelectionChanged(); }
    }

    /// <summary>At least one coding agent is picked in Setup.</summary>
    public bool HasAgentClients => UseOpenCode || UseClaudeCode || UseKilo;

    /// <summary>No coding agent is picked: the main window says where to pick one.</summary>
    public bool HasNoAgentClients => !HasAgentClients;

    /// <summary>Setup shows the OpenCode / Claude Code row when either of them is picked.</summary>
    public bool ShowOpenCodeOrClaudeCode => UseOpenCode || UseClaudeCode;

    /// <summary>OpenCode is picked and has a config path, so it can be written.</summary>
    private bool OpenCodeReady => UseOpenCode && !string.IsNullOrWhiteSpace(OpenCodePath);

    /// <summary>Claude Code is picked and has a settings path, so it can be written.</summary>
    private bool ClaudeCodeReady => UseClaudeCode && !string.IsNullOrWhiteSpace(ClaudeCodePath);

    /// <summary>Kilo is picked and has a config path, so it can be written.</summary>
    private bool KiloReady => UseKilo && !string.IsNullOrWhiteSpace(KiloPath);

    /// <summary>
    /// Set by the view: shown after a model loads with one tick box per agent config that is
    /// about to be updated. Returns the agents the user left ticked; an empty result skips them
    /// all. Null = update every listed agent without asking (tests and headless use).
    /// </summary>
    public Func<IReadOnlyList<AgentSyncTarget>, Task<IReadOnlyCollection<AgentClient>>>? ChooseAgentSyncs { get; set; }

    private void LoadAgentSelection()
    {
        UseOpenCode = _config.UseOpenCode ?? !string.IsNullOrWhiteSpace(_config.OpenCodePath);
        UseClaudeCode = _config.UseClaudeCode ?? !string.IsNullOrWhiteSpace(_config.ClaudeCodeSettingsPath);
        UseKilo = _config.UseKilo ?? !string.IsNullOrWhiteSpace(_config.KiloConfigPath);
    }

    private void SaveAgentSelection()
    {
        _config.UseOpenCode = UseOpenCode;
        _config.UseClaudeCode = UseClaudeCode;
        _config.UseKilo = UseKilo;
    }

    /// <summary>
    /// After a successful load: lists the picked agents that sync on load, lets the user untick
    /// any of them for this load, then updates the ones still ticked. Agents not picked in Setup
    /// are never listed or touched. <paramref name="isServing"/> replaces the running-server
    /// check in tests.
    /// </summary>
    internal async Task SyncAgentsAfterLoadAsync(ModelConfig cfg, Func<bool>? isServing = null)
    {
        var vision = ExtraArgs.HasVision(cfg.ExtraArgs, ModelsFolder);
        var targets = new List<AgentSyncTarget>();

        if (OpenCodeReady && SyncOpenCode)
        {
            var imageNote = vision ? ", image input" : string.Empty;
            targets.Add(new AgentSyncTarget(AgentClient.OpenCode, "OpenCode", OpenCodePath,
                $"Model {cfg.Alias} (context {cfg.ContextSize}{imageNote})\n{DescribeFeatures()}"));
        }
        if (ClaudeCodeReady && SyncClaudeCode)
            targets.Add(new AgentSyncTarget(AgentClient.ClaudeCode, "Claude Code", ClaudeCodePath, DescribeClaudeCode(cfg)));
        if (KiloReady && SyncKilo)
            targets.Add(new AgentSyncTarget(AgentClient.Kilo, "Kilo", KiloPath, DescribeKilo(cfg)));

        if (targets.Count == 0)
            return;

        IReadOnlyCollection<AgentClient> picked = ChooseAgentSyncs is null
            ? targets.Select(t => t.Client).ToList()
            : await ChooseAgentSyncs(targets);
        var chosen = new HashSet<AgentClient>(picked);

        // Every listed agent the user unticked (or all of them for "Skip all") is left alone.
        foreach (var target in targets.Where(t => !chosen.Contains(t.Client)))
        {
            AppendLog($"{target.Name}: skipped for this load; {target.Path} was not changed.");
            SetAgentStatus(target.Client, "Skipped for this load");
        }

        var toSync = targets.Where(t => chosen.Contains(t.Client)).ToList();
        if (toSync.Count == 0)
            return;

        // The server can exit (e.g. out of GPU memory) while the dialog is open; don't
        // point the agents at a model that is no longer being served.
        var stillRunning = isServing?.Invoke()
                           ?? (_launcher.IsRunning
                               && string.Equals(_runningProfile, cfg.ProfileName, StringComparison.Ordinal));
        if (!stillRunning)
        {
            AppendLog($"Agent config update skipped: \"{cfg.ProfileName}\" is no longer running.");
            foreach (var target in toSync)
                SetAgentStatus(target.Client, "Skipped: server stopped");
            return;
        }

        foreach (var target in toSync)
        {
            switch (target.Client)
            {
                case AgentClient.OpenCode:
                    var result = _openCode.Sync(OpenCodePath, cfg.Alias, cfg.ProfileName,
                                                cfg.ContextSize, cfg.Host, cfg.Port, BuildFeatures(),
                                                vision: vision);
                    AppendLog("OpenCode: " + result.Message);
                    OpenCodeStatus = result.Changed
                        ? $"Synced, context {cfg.ContextSize:N0}"
                        : "Not synced: " + result.Message;
                    break;
                case AgentClient.ClaudeCode:
                    SyncClaudeCodeFor(cfg);
                    break;
                case AgentClient.Kilo:
                    await SyncKiloForAsync(cfg);
                    break;
            }
        }
    }

    private void SetAgentStatus(AgentClient client, string status)
    {
        switch (client)
        {
            case AgentClient.OpenCode: OpenCodeStatus = status; break;
            case AgentClient.ClaudeCode: ClaudeCodeStatus = status; break;
            case AgentClient.Kilo: KiloStatus = status; break;
        }
    }

    private void OnAgentSelectionChanged()
    {
        OnPropertyChanged(nameof(HasAgentClients));
        OnPropertyChanged(nameof(HasNoAgentClients));
        OnPropertyChanged(nameof(ShowOpenCodeOrClaudeCode));
        ApplyOpenCodeFeaturesCommand?.RaiseCanExecuteChanged();
        ApplyClaudeCodeCommand?.RaiseCanExecuteChanged();
        RestoreClaudeCodeCommand?.RaiseCanExecuteChanged();
        ApplyKiloCommand?.RaiseCanExecuteChanged();
        ApplyKiloFeaturesCommand?.RaiseCanExecuteChanged();
        RaiseGitHubCommands();
        UpdateClientStatuses();
        RefreshPushHookStatus();
    }
}
