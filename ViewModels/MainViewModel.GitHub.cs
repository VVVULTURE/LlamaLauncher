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
    internal void UseGitHubService(GitHubAuthService service) => _github = service;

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
                                                _ => CanUseGitHubToken() && GitHubTargets().Count > 0);
        RemoveGitHubAuthCommand = new RelayCommand(_ => RemoveGitHubAuth(),
                                                   _ => !GitHubBusy && GitHubTargets().Count > 0);
        DeleteGitHubTokenCommand = new RelayCommand(_ => DeleteGitHubToken(), _ => !GitHubBusy);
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
        RefreshGitHubStatus();
    }

    private void SaveGitHubSettings()
    {
        _config.GitHubAuthKilo = GitHubKilo;
        _config.GitHubAuthOpenCode = GitHubOpenCode;
        _config.GitHubAuthClaudeCode = GitHubClaude;
    }

    private void RefreshGitHubStatus()
    {
        var stored = GitHub.HasStoredToken
            ? $"A GitHub token is stored in your {GitHubAuthService.EnvVar} variable."
            : "No GitHub token is stored yet.";
        var claude = GitHub.ClaudeInstalled
            ? ""
            : " Claude Code was not found (a native claude.exe is needed), so it cannot be chosen here.";
        var persist = GitHub.CanPersistToken
            ? ""
            : $" On this system the variable cannot be saved for you; add {GitHubAuthService.EnvVar} to your shell profile too.";
        GitHubStatus = stored + claude + persist;
    }

    private bool CanUseGitHubToken() => !GitHubBusy && !string.IsNullOrWhiteSpace(GitHubToken);

    private void RaiseGitHubCommands()
    {
        CheckGitHubTokenCommand?.RaiseCanExecuteChanged();
        AddGitHubAuthCommand?.RaiseCanExecuteChanged();
        RemoveGitHubAuthCommand?.RaiseCanExecuteChanged();
        DeleteGitHubTokenCommand?.RaiseCanExecuteChanged();
    }

    private HashSet<GitHubAuthService.Tool> GitHubTargets()
    {
        var set = new HashSet<GitHubAuthService.Tool>();
        if (GitHubKilo) set.Add(GitHubAuthService.Tool.Kilo);
        if (GitHubOpenCode) set.Add(GitHubAuthService.Tool.OpenCode);
        if (GitHubClaude) set.Add(GitHubAuthService.Tool.ClaudeCode);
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
        finally { GitHubBusy = false; }
    }

    private async Task AddGitHubAuthAsync()
    {
        GitHubBusy = true;
        GitHubResult = "Working…";
        try
        {
            var report = await GitHub.AddAsync(GitHubToken, GitHubTargets(), KiloPath, OpenCodePath);
            Show(report);
            if (report.Ok) GitHubToken = string.Empty; // the secret no longer needs to sit in the text box
        }
        finally
        {
            GitHubBusy = false;
            RefreshGitHubStatus();
        }
    }

    private void RemoveGitHubAuth()
    {
        Show(GitHub.Remove(GitHubTargets(), KiloPath, OpenCodePath, deleteToken: false));
    }

    private void DeleteGitHubToken()
    {
        Show(GitHub.Remove(new HashSet<GitHubAuthService.Tool>(), KiloPath, OpenCodePath, deleteToken: true));
        RefreshGitHubStatus();
    }

    private void Show(GitHubAuthService.Report report)
    {
        GitHubResult = string.Join(Environment.NewLine, report.Lines);
        foreach (var line in report.Lines) AppendLog("GitHub: " + line);
    }
}
