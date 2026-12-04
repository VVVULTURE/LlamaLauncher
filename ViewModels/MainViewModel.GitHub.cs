using LlamaLauncher.Mvvm;
using LlamaLauncher.Services;

namespace LlamaLauncher.ViewModels;

/// <summary>Setup's "Add GitHub authentication" card.</summary>
public sealed partial class MainViewModel
{
    /// <summary>Where a classic token is created; the scopes and a description are pre-filled.</summary>
    public const string ClassicTokenPage =
        "https://github.com/settings/tokens/new?description=LlamaLauncher&scopes=repo,read:org";

    /// <summary>Where a fine-grained token is created.</summary>
    public const string FineGrainedTokenPage = "https://github.com/settings/personal-access-tokens/new";

    private GitHubAuthService? _github;
    private GitHubAuthService GitHub => _github ??= new GitHubAuthService(kilo: _kilo, opencode: _openCode);

    /// <summary>Lets tests supply a service that does not touch the real environment or network.</summary>
    internal void UseGitHubService(GitHubAuthService service)
    {
        _github = service;
        RefreshGitHubStatus();
    }

    public RelayCommand OpenClassicTokenPageCommand { get; private set; } = null!;
    public RelayCommand OpenFineGrainedTokenPageCommand { get; private set; } = null!;
    public RelayCommand CheckGitHubTokenCommand { get; private set; } = null!;
    public RelayCommand AddGitHubAuthCommand { get; private set; } = null!;
    public RelayCommand RemoveGitHubAuthCommand { get; private set; } = null!;
    public RelayCommand DeleteGitHubTokenCommand { get; private set; } = null!;

    private void InitializeGitHubCommands()
    {
        OpenClassicTokenPageCommand = new RelayCommand(_ => OpenUrl(ClassicTokenPage));
        OpenFineGrainedTokenPageCommand = new RelayCommand(_ => OpenUrl(FineGrainedTokenPage));
        CheckGitHubTokenCommand = new RelayCommand(_ => _ = CheckGitHubTokenAsync(), _ => CanUseGitHubToken());
        AddGitHubAuthCommand = new RelayCommand(_ => _ = AddGitHubAuthAsync(),
                                                _ => CanAddGitHubAuth() && GitHubTargets().Count > 0);
        RemoveGitHubAuthCommand = new RelayCommand(_ => _ = RemoveGitHubAuthAsync(),
                                                   _ => !GitHubBusy && GitHubTargets().Count > 0);
        DeleteGitHubTokenCommand = new RelayCommand(_ => _ = DeleteGitHubTokenAsync(), _ => !GitHubBusy);
    }

    // ---- State ---------------------------------------------------------------------------

    private string _gitHubToken = string.Empty;
    /// <summary>What the user pasted. Never saved and never logged; cleared after a successful add.</summary>
    public string GitHubToken
    {
        get => _gitHubToken;
        set { if (SetProperty(ref _gitHubToken, value)) RaiseGitHubCommands(); }
    }

    private bool _gitHubKilo;
    public bool GitHubKilo { get => _gitHubKilo; set { if (SetProperty(ref _gitHubKilo, value)) RaiseGitHubCommands(); } }

    private bool _gitHubOpenCode;
    public bool GitHubOpenCode { get => _gitHubOpenCode; set { if (SetProperty(ref _gitHubOpenCode, value)) RaiseGitHubCommands(); } }

    private bool _gitHubClaude;
    public bool GitHubClaude { get => _gitHubClaude; set { if (SetProperty(ref _gitHubClaude, value)) RaiseGitHubCommands(); } }

    private bool _gitHubReadOnly = true;
    /// <summary>Read-only GitHub access: the agents can read but not push, merge or edit. Applied by Add / update.</summary>
    public bool GitHubReadOnly { get => _gitHubReadOnly; set => SetProperty(ref _gitHubReadOnly, value); }

    private bool _hasStoredGitHubToken;

    private bool _gitHubBusy;
    public bool GitHubBusy { get => _gitHubBusy; private set { if (SetProperty(ref _gitHubBusy, value)) RaiseGitHubCommands(); } }

    private string _gitHubStatus = string.Empty;
    /// <summary>Whether a token is stored, and whether Claude Code can be configured.</summary>
    public string GitHubStatus { get => _gitHubStatus; private set => SetProperty(ref _gitHubStatus, value); }

    private string _gitHubResult = string.Empty;
    /// <summary>What the last action did, one line per step.</summary>
    public string GitHubResult { get => _gitHubResult; private set => SetProperty(ref _gitHubResult, value); }

    private void LoadGitHubSettings()
    {
        GitHubKilo = _config.GitHubAuthKilo;
        GitHubOpenCode = _config.GitHubAuthOpenCode;
        GitHubClaude = _config.GitHubAuthClaudeCode;
        GitHubReadOnly = _config.GitHubReadOnly;
        RefreshGitHubStatus();
    }

    private void SaveGitHubSettings()
    {
        _config.GitHubAuthKilo = GitHubKilo;
        _config.GitHubAuthOpenCode = GitHubOpenCode;
        _config.GitHubAuthClaudeCode = GitHubClaude;
        _config.GitHubReadOnly = GitHubReadOnly;
    }

    private void RefreshGitHubStatus()
    {
        _hasStoredGitHubToken = GitHub.HasStoredToken;
        var stored = _hasStoredGitHubToken
            ? $"A GitHub token is stored in your {GitHubAuthService.EnvVar} variable. To add another tool or change " +
              "read-only, leave the box empty and press Add / update."
            : "No GitHub token is stored yet.";
        var claude = GitHub.ClaudeInstalled
            ? ""
            : " Claude Code was not found (a native claude.exe is needed), so it cannot be chosen here.";
        var persist = GitHub.CanPersistToken
            ? ""
            : $" On this system the variable cannot be saved for you; add {GitHubAuthService.EnvVar} to your shell profile too.";
        GitHubStatus = stored + claude + persist;
        RaiseGitHubCommands();
    }

    private bool CanUseGitHubToken() => !GitHubBusy && !string.IsNullOrWhiteSpace(GitHubToken);

    /// <summary>A pasted token, or (with the box empty) the one already stored.</summary>
    private bool CanAddGitHubAuth() => !GitHubBusy && (!string.IsNullOrWhiteSpace(GitHubToken) || _hasStoredGitHubToken);

    private void RaiseGitHubCommands()
    {
        CheckGitHubTokenCommand?.RaiseCanExecuteChanged();
        AddGitHubAuthCommand?.RaiseCanExecuteChanged();
        RemoveGitHubAuthCommand?.RaiseCanExecuteChanged();
        DeleteGitHubTokenCommand?.RaiseCanExecuteChanged();
    }

    /// <summary>The ticked tools, leaving out any coding agent not picked in Setup.</summary>
    private HashSet<GitHubAuthService.Tool> GitHubTargets()
    {
        var set = new HashSet<GitHubAuthService.Tool>();
        if (GitHubKilo && UseKilo) set.Add(GitHubAuthService.Tool.Kilo);
        if (GitHubOpenCode && UseOpenCode) set.Add(GitHubAuthService.Tool.OpenCode);
        if (GitHubClaude && UseClaudeCode) set.Add(GitHubAuthService.Tool.ClaudeCode);
        return set;
    }

    // ---- Actions -------------------------------------------------------------------------

    private async Task CheckGitHubTokenAsync()
    {
        if (GitHubAuthService.FormatProblem(GitHubToken) is { } problem) { GitHubResult = problem; return; }
        GitHubBusy = true;
        GitHubResult = "Asking GitHub…";
        try
        {
            var check = await GitHub.CheckAsync(GitHubToken);
            GitHubResult = check.Message;
        }
        catch (Exception ex)
        {
            // Fire-and-forget from the command: show the failure instead of leaving "Asking GitHub…".
            GitHubResult = "Checking the token failed: " + SecretMask.Mask(ex.Message);
        }
        finally { GitHubBusy = false; }
    }

    /// <summary>
    /// Adding stores the token (a Windows environment-variable change broadcasts a settings
    /// message, which can stall), runs kilo config check and the claude CLI, so like Remove it
    /// runs off the UI thread. Without this, whether those steps ran on the UI thread depended
    /// on whether the GitHub check before them completed asynchronously.
    /// </summary>
    private async Task AddGitHubAuthAsync()
    {
        var token = GitHubToken;
        var targets = GitHubTargets();
        var kiloPath = KiloPath;
        var openCodePath = OpenCodePath;
        var readOnly = GitHubReadOnly;
        var github = GitHub;
        GitHubBusy = true;
        GitHubResult = "Working…";
        try
        {
            var report = await Task.Run(() => github.AddAsync(token, targets, kiloPath, openCodePath, readOnly));
            Show(report, KeepGitHubToolTicked(report.Succeeded));
            if (report.Ok) GitHubToken = string.Empty; // the secret no longer needs to sit in the text box
        }
        catch (Exception ex)
        {
            // Fire-and-forget from the command: an escaping exception would be lost or end the process.
            GitHubResult = "Adding GitHub authentication failed: " + SecretMask.Mask(ex.Message);
        }
        finally
        {
            GitHubBusy = false;
            RefreshGitHubStatus();
        }
    }

    /// <summary>
    /// Removing runs kilo config check and the claude CLI (each can take many seconds), so it is
    /// kept off the UI thread.
    /// </summary>
    private async Task RemoveGitHubAuthAsync()
    {
        var targets = GitHubTargets();
        var kiloPath = KiloPath;
        var openCodePath = OpenCodePath;
        GitHubBusy = true;
        GitHubResult = "Working…";
        try
        {
            var report = await Task.Run(() => GitHub.Remove(targets, kiloPath, openCodePath, deleteToken: false));
            Show(report, UntickGitHubToolIfUnused(report.Succeeded));
        }
        catch (Exception ex)
        {
            GitHubResult = "Removing GitHub authentication failed: " + SecretMask.Mask(ex.Message);
        }
        finally
        {
            GitHubBusy = false;
            RefreshGitHubStatus();
        }
    }

    private async Task DeleteGitHubTokenAsync()
    {
        try
        {
            if (ConfirmAction is not null &&
                !await ConfirmAction("Delete the stored GitHub token?",
                    $"This deletes the {GitHubAuthService.EnvVar} environment variable. Kilo, OpenCode and " +
                    "Claude Code will no longer be able to sign in to GitHub until you add a token again. " +
                    "The token itself stays valid on GitHub; revoke it there if you no longer need it.",
                    "Delete token"))
                return;

            GitHubBusy = true;
            GitHubResult = "Working…";
            var kiloPath = KiloPath;
            var openCodePath = OpenCodePath;
            // Changing a user environment variable broadcasts a settings change on Windows, which can stall.
            var report = await Task.Run(() => GitHub.Remove(new HashSet<GitHubAuthService.Tool>(),
                                                            kiloPath, openCodePath, deleteToken: true));
            Show(report);
        }
        catch (Exception ex)
        {
            GitHubResult = "Deleting the token failed: " + SecretMask.Mask(ex.Message);
        }
        finally
        {
            GitHubBusy = false;
            RefreshGitHubStatus();
        }
    }

    // ---- Agent tools tick ---------------------------------------------------------------

    private McpOption? GitHubToolOption => McpServers.FirstOrDefault(
        o => string.Equals(o.Id, GitHubMcp.Id, StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// Loading a model (and "Apply tools") enables exactly the MCP servers ticked under Agent tools
    /// and disables the rest in opencode.json and the Kilo config. Without this, the GitHub server
    /// added here would be switched off again on the next load. Saved with the other settings.
    /// </summary>
    internal string? KeepGitHubToolTicked(IReadOnlySet<GitHubAuthService.Tool> succeeded)
    {
        if (!succeeded.Contains(GitHubAuthService.Tool.Kilo) && !succeeded.Contains(GitHubAuthService.Tool.OpenCode))
            return null;
        if (GitHubToolOption is not { IsEnabled: false } option)
            return null;

        option.IsEnabled = true;
        return "Agent tools: GitHub is now ticked, so loading a model keeps the server on. " +
               "It applies to both Kilo and OpenCode when they sync; untick it there to turn GitHub off.";
    }

    /// <summary>
    /// After a remove, unticks GitHub under Agent tools when no synced file-based tool still uses it,
    /// so the next load does not add it straight back. Otherwise explains why it stays ticked.
    /// </summary>
    internal string? UntickGitHubToolIfUnused(IReadOnlySet<GitHubAuthService.Tool> removed)
    {
        if (GitHubToolOption is not { IsEnabled: true } option)
            return null;

        var removedFromFiles = removed.Where(t => t != GitHubAuthService.Tool.ClaudeCode).ToList();
        if (removedFromFiles.Count == 0)
            return null;

        var stillUsing = new List<string>();
        if (KiloReady && !removed.Contains(GitHubAuthService.Tool.Kilo))
            stillUsing.Add("Kilo");
        if (OpenCodeReady && !removed.Contains(GitHubAuthService.Tool.OpenCode))
            stillUsing.Add("OpenCode");

        if (stillUsing.Count == 0)
        {
            option.IsEnabled = false;
            return "Agent tools: GitHub is now unticked, so loading a model will not add it back.";
        }

        return $"Agent tools: GitHub is still ticked because {string.Join(" and ", stillUsing)} is set up too, " +
               $"so the next model load adds it back to {string.Join(" and ", removedFromFiles)}. " +
               "Untick GitHub under Agent tools to turn it off everywhere.";
    }

    private void Show(GitHubAuthService.Report report, string? extraLine = null)
    {
        var lines = extraLine is null ? report.Lines.ToList() : report.Lines.Append(extraLine).ToList();
        GitHubResult = string.Join(Environment.NewLine, lines);
        foreach (var line in lines) AppendLog("GitHub: " + line);
    }
}
