using System.Diagnostics;
using LlamaLauncher.Mvvm;
using LlamaLauncher.Services;

namespace LlamaLauncher.ViewModels;

/// <summary>In-app update check, banner, and one-click upgrade.</summary>
public sealed partial class MainViewModel
{
    private readonly UpdateService _updates = new();
    private UpdateCheckResult? _pendingUpdate;

    public RelayCommand CheckForUpdatesCommand { get; private set; } = null!;
    public RelayCommand UpgradeCommand { get; private set; } = null!;
    public RelayCommand ReleaseNotesCommand { get; private set; } = null!;
    public RelayCommand SkipUpdateCommand { get; private set; } = null!;
    public RelayCommand DismissUpdateCommand { get; private set; } = null!;

    /// <summary>Set by the view: closes the app so an upgrade can finish.</summary>
    public Action? RequestShutdown { get; set; }

    /// <summary>The running version, e.g. "v1.6".</summary>
    public string VersionText => "v" + UpdateService.Display(UpdateService.CurrentVersion);

    private bool _checkUpdatesOnStartup = true;
    public bool CheckUpdatesOnStartup
    {
        get => _checkUpdatesOnStartup;
        set => SetProperty(ref _checkUpdatesOnStartup, value);
    }

    private string _updateCheckStatus = string.Empty;
    /// <summary>Result of the last manual check, shown next to the button in Setup.</summary>
    public string UpdateCheckStatus
    {
        get => _updateCheckStatus;
        private set => SetProperty(ref _updateCheckStatus, value);
    }

    private bool _updateBannerVisible;
    public bool UpdateBannerVisible
    {
        get => _updateBannerVisible;
        private set => SetProperty(ref _updateBannerVisible, value);
    }

    private string _updateMessage = string.Empty;
    public string UpdateMessage
    {
        get => _updateMessage;
        private set => SetProperty(ref _updateMessage, value);
    }

    private string _updateDetail = string.Empty;
    /// <summary>Second line of the banner: what Upgrade will do, or download progress.</summary>
    public string UpdateDetail
    {
        get => _updateDetail;
        private set => SetProperty(ref _updateDetail, value);
    }

    private string _upgradeButtonText = "Upgrade";
    public string UpgradeButtonText
    {
        get => _upgradeButtonText;
        private set => SetProperty(ref _upgradeButtonText, value);
    }

    private bool _updateBusy;
    public bool UpdateBusy
    {
        get => _updateBusy;
        private set
        {
            if (SetProperty(ref _updateBusy, value))
                RaiseUpdateCommands();
        }
    }

    private void InitializeUpdateCommands()
    {
        CheckForUpdatesCommand = new RelayCommand(_ => _ = CheckForUpdatesAsync(manual: true), _ => !UpdateBusy);
        UpgradeCommand = new RelayCommand(_ => Upgrade(), _ => !UpdateBusy && _pendingUpdate is not null);
        ReleaseNotesCommand = new RelayCommand(_ => OpenUrl(_pendingUpdate?.Latest?.HtmlUrl ?? UpdateService.ReleasesPage));
        SkipUpdateCommand = new RelayCommand(_ => SkipUpdate(), _ => !UpdateBusy && _pendingUpdate is not null);
        DismissUpdateCommand = new RelayCommand(_ => UpdateBannerVisible = false, _ => !UpdateBusy);
    }

    private void RaiseUpdateCommands()
    {
        CheckForUpdatesCommand.RaiseCanExecuteChanged();
        UpgradeCommand.RaiseCanExecuteChanged();
        SkipUpdateCommand.RaiseCanExecuteChanged();
        DismissUpdateCommand.RaiseCanExecuteChanged();
    }

    /// <summary>Called by the view once the window is shown.</summary>
    public Task CheckForUpdatesOnStartupAsync()
    {
        if (!CheckUpdatesOnStartup) return Task.CompletedTask;
        if (UpdateService.IsDevBuild)
        {
            // A dev build reports 1.0.0; don't announce every release as an update to it.
            AppendLog("Development build: skipped the automatic update check (Check for updates still works).");
            return Task.CompletedTask;
        }
        return CheckForUpdatesAsync(manual: false);
    }

    /// <summary>
    /// Asks GitHub for the latest release. A startup check stays quiet unless there is a
    /// new version you haven't skipped; a manual check always reports its result.
    /// </summary>
    public async Task CheckForUpdatesAsync(bool manual)
    {
        if (UpdateBusy) return;
        UpdateBusy = true;
        try
        {
            if (manual)
            {
                AppendLog("Checking for updates...");
                UpdateCheckStatus = "Checking for updates...";
            }
            var result = await _updates.CheckAsync();
            if (manual) UpdateCheckStatus = result.Message;

            if (!result.IsNewer || result.Latest is null)
            {
                if (manual || result.Latest is null && result.Message.Contains("failed", StringComparison.Ordinal))
                    AppendLog(result.Message);
                return;
            }

            var latest = UpdateService.Display(result.Latest.Version);
            if (!manual && string.Equals(_config.SkippedUpdateVersion, latest, StringComparison.Ordinal))
                return;

            AppendLog(result.Message);
            ShowUpdate(result);
        }
        catch (Exception ex)
        {
            // Callers fire-and-forget this (startup and the Setup button), so nothing may escape.
            AppendLog($"Update check failed: {ex.Message}");
            if (manual) UpdateCheckStatus = $"Update check failed: {ex.Message}";
        }
        finally
        {
            UpdateBusy = false;
        }
    }

    private void ShowUpdate(UpdateCheckResult result)
    {
        _pendingUpdate = result;
        UpdateMessage = result.Message;

        var canSelfUpgrade = result.Kind != InstallKind.Unknown && result.Asset is not null;
        UpgradeButtonText = canSelfUpgrade ? "Upgrade" : "Download";
        UpdateDetail = canSelfUpgrade
            ? result.Kind switch
            {
                InstallKind.WindowsInstaller => "Upgrade downloads the new installer, closes LlamaLauncher, installs, and reopens it. A running server is stopped.",
                InstallKind.WindowsPortable => "Upgrade replaces this exe with the new one and reopens it. A running server is stopped.",
                InstallKind.LinuxDeb => "Upgrade downloads the .deb and asks for your password to install it. A running server is stopped.",
                _ => "Upgrade replaces this folder with the new version (your profiles are kept) and reopens it. A running server is stopped."
            }
            : result.Kind == InstallKind.Unknown
                ? "This copy wasn't installed from a release, so Download opens the release page."
                : "The release has no file for this kind of install yet; Download opens the release page.";

        UpdateBannerVisible = true;
        RaiseUpdateCommands();
    }

    private async void Upgrade()
    {
        var pending = _pendingUpdate;
        if (pending?.Latest is null) return;

        if (pending.Kind == InstallKind.Unknown || pending.Asset is null)
        {
            OpenUrl(pending.Latest.HtmlUrl.Length > 0 ? pending.Latest.HtmlUrl : UpdateService.ReleasesPage);
            return;
        }

        if (UpdateService.SelfUpgradeBlocker(pending.Kind) is { } blocker)
        {
            AppendLog(blocker);
            UpdateDetail = blocker;
            return;
        }

        UpdateBusy = true;
        var exitApp = false;
        try
        {
            var asset = pending.Asset;
            AppendLog($"Downloading {asset.Name} ...");
            var lastShown = -1;
            var progress = new Progress<double>(p =>
            {
                var pct = (int)(p * 100);
                if (pct == lastShown) return;
                lastShown = pct;
                UpdateDetail = $"Downloading {asset.Name}: {pct}%";
            });

            var file = await _updates.DownloadAsync(asset, progress);
            UpdateDetail = "Installing...";
            AppendLog(asset.Sha256 is null
                ? $"Downloaded {asset.Name}. Its size matches the release, but GitHub published no SHA-256 for it, so its content wasn't checked."
                : $"Downloaded {asset.Name}; size and SHA-256 match the release.");

            PersistSettings();
            var start = await _updates.StartUpgradeAsync(pending.Kind, file);
            AppendLog(start.Message);
            UpdateDetail = start.Message;
            exitApp = start.ExitApp;
        }
        catch (Exception ex)
        {
            AppendLog($"Upgrade failed: {ex.Message}");
            UpdateDetail = $"Upgrade failed: {ex.Message}. Release notes has the manual download.";
        }

        if (!exitApp)
        {
            UpdateBusy = false;
            return;
        }

        // The upgrade has started (the installer or the new copy is running). Closing is outside
        // the try above, so a problem here is not reported as a failed upgrade. UpdateBusy stays
        // set: this copy must not start a second upgrade.
        const string closeToFinish = "Close LlamaLauncher to finish the upgrade.";
        try
        {
            if (RequestShutdown is null)
            {
                AppendLog(closeToFinish);
                UpdateDetail = closeToFinish;
            }
            else
            {
                RequestShutdown();
            }
        }
        catch (Exception ex)
        {
            AppendLog($"LlamaLauncher could not close itself ({ex.Message}). {closeToFinish}");
            UpdateDetail = closeToFinish;
        }
    }

    private void SkipUpdate()
    {
        if (_pendingUpdate?.Latest is null) return;
        _config.SkippedUpdateVersion = UpdateService.Display(_pendingUpdate.Latest.Version);
        PersistSettings();
        AppendLog($"Skipping version {_config.SkippedUpdateVersion}; Check for updates still shows it.");
        UpdateBannerVisible = false;
    }

    private void OpenUrl(string url)
    {
        try
        {
            Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            AppendLog($"Couldn't open {url}: {ex.Message}");
        }
    }
}
