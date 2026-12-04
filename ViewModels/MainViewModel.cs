using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO;
using Avalonia.Threading;
using LlamaLauncher.Models;
using LlamaLauncher.Mvvm;
using LlamaLauncher.Services;

namespace LlamaLauncher.ViewModels;

public sealed partial class MainViewModel : ObservableObject
{
    private readonly ConfigService _configService = new();
    private readonly ModelScanner _scanner = new();
    private readonly LlamaServerLauncher _launcher = new();
    private readonly OpenCodeSyncService _openCode = new();
    private readonly ClaudeCodeSyncService _claudeCode = new();
    private readonly KiloCli _kiloCli = new();
    private readonly KiloSyncService _kilo;
    private readonly PresetIniService _presetIni = new();
    private readonly ChatTemplateService _chatTemplate = new();

    private AppConfig _config = new();
    /// <summary>Profile key of the model last launched, while the server runs.</summary>
    private string? _runningProfile;
    private HashSet<string> _onDisk = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Profiles kept in the JSON but not listed, because their model file isn't downloaded.</summary>
    public int HiddenProfileCount { get; private set; }

    /// <summary>" (N more hidden: model not downloaded)", or empty.</summary>
    private string HiddenNote => HiddenProfileCount == 0
        ? string.Empty
        : $"; {HiddenProfileCount} more hidden (model file not in the models folder)";

    public MainViewModel()
    {
        _kilo = new KiloSyncService(_kiloCli);
        ApplyKiloFeaturesCommand = new RelayCommand(_ => ApplyKiloFeatures(), _ => UseKilo);
        ApplyKiloCommand = new RelayCommand(_ => ApplyKilo(), _ => CanApplyKilo());
        UseDefaultKiloPathCommand = new RelayCommand(_ => KiloPath = KiloSyncService.DefaultConfigPath());
        InitializeGitHubCommands();
        foreach (var tool in KiloPermissions.Tools)
            KiloPermissionOptions.Add(new KiloPermissionOption(tool));
        SaveCommand = new RelayCommand(_ => Save(), _ => Editor is not null);
        CancelCommand = new RelayCommand(_ => Cancel(), _ => Editor is { IsDirty: true });
        LoadCommand = new RelayCommand(_ => LoadModel(), _ => CanLoad());
        StopCommand = new RelayCommand(_ => StopServer(), _ => !_starting && !_stopping && _launcher.IsRunning);
        RescanCommand = new RelayCommand(_ => RescanAndSavePaths());
        DuplicateCommand = new RelayCommand(_ => DuplicateProfile(), _ => _selectedModel is not null);
        DeleteProfileCommand = new RelayCommand(_ => DeleteProfile(), _ => _selectedModel is not null && !_starting && !_stopping);
        ClearLogCommand = new RelayCommand(_ => ClearLog());
        WriteIniCommand = new RelayCommand(_ => WriteIni(announce: true));
        ApplyOpenCodeFeaturesCommand = new RelayCommand(_ => ApplyOpenCodeFeatures(), _ => UseOpenCode);
        ApplyClaudeCodeCommand = new RelayCommand(_ => ApplyClaudeCode(), _ => CanApplyClaudeCode());
        RestoreClaudeCodeCommand = new RelayCommand(_ => RestoreClaudeCode(),
            _ => !string.IsNullOrWhiteSpace(ClaudeCodePath));
        UseDefaultClaudeCodePathCommand = new RelayCommand(_ =>
            ClaudeCodePath = ClaudeCodeSyncService.DefaultSettingsPath());
        FixTemplateCommand = new RelayCommand(_ => FixTemplate(),
            _ => Editor is not null && !string.IsNullOrWhiteSpace(Editor.FileName));
        InitializeUpdateCommands();
        InitializeClusterCommands();
        InitializeGpuCommands();
        InitializePushCommands();

        _launcher.OutputReceived += line => Dispatch(() =>
        {
            AppendLog(line);
            Telemetry.OnLogLine(line);
        });
        _launcher.Exited += code => Dispatch(() =>
        {
            // Only exits LlamaLauncher didn't ask for get here (Stop and a model switch clear the process first).
            NotifyServerExited(_runningProfile, code);
            ServerStatus = $"Exited (code {code})";
            _runningProfile = null;
            AppendLog($"[server exited with code {code}]");
            Telemetry.OnServerStopped();
            OnRunningProfileChanged();
            RaiseCommands();
        });
    }

    // ---- Commands ----------------------------------------------------------
    public RelayCommand SaveCommand { get; }
    public RelayCommand CancelCommand { get; }
    public RelayCommand LoadCommand { get; }
    public RelayCommand StopCommand { get; }
    public RelayCommand RescanCommand { get; }
    public RelayCommand DuplicateCommand { get; }
    public RelayCommand DeleteProfileCommand { get; }
    public RelayCommand ClearLogCommand { get; }
    public RelayCommand WriteIniCommand { get; }
    public RelayCommand FixTemplateCommand { get; }
    public RelayCommand ApplyOpenCodeFeaturesCommand { get; }
    public RelayCommand ApplyClaudeCodeCommand { get; }
    public RelayCommand RestoreClaudeCodeCommand { get; }
    public RelayCommand UseDefaultClaudeCodePathCommand { get; }
    public RelayCommand ApplyKiloFeaturesCommand { get; }
    public RelayCommand ApplyKiloCommand { get; }
    public RelayCommand UseDefaultKiloPathCommand { get; }

    // ---- Bound state -------------------------------------------------------
    public ObservableCollection<ModelListItem> Models { get; } = new();

    private ModelListItem? _selectedModel;
    public ModelListItem? SelectedModel
    {
        get => _selectedModel;
        set
        {
            if (SetProperty(ref _selectedModel, value))
            {
                BuildEditor();
                RaiseCommands();
            }
        }
    }

    private ModelConfigViewModel? _editor;
    public ModelConfigViewModel? Editor
    {
        get => _editor;
        private set => SetProperty(ref _editor, value);
    }

    private string _serverPath = @"C:\llama\llama-server.exe";
    public string ServerPath
    {
        get => _serverPath;
        set
        {
            // Start the (cached) llama-server --help probe now, off the UI thread, so Load,
            // the command preview and the INI writer don't stall on it later.
            if (SetProperty(ref _serverPath, value)) ServerCapabilities.Prewarm(value);
        }
    }

    private string _modelsFolder = @"C:\llama\models";
    public string ModelsFolder { get => _modelsFolder; set => SetProperty(ref _modelsFolder, value); }

    private string _openCodePath = string.Empty;
    public string OpenCodePath
    {
        get => _openCodePath;
        set { if (SetProperty(ref _openCodePath, value)) RefreshPushHookStatus(); }
    }

    private bool _syncOpenCode = true;
    public bool SyncOpenCode { get => _syncOpenCode; set => SetProperty(ref _syncOpenCode, value); }

    /// <summary>Curated MCP servers shown as checkboxes and applied to opencode.json.</summary>
    public ObservableCollection<McpOption> McpServers { get; } = new();

    private bool _enableLsp = true;
    /// <summary>Turns on OpenCode's built-in LSP servers (C# diagnostics after every edit).</summary>
    public bool EnableLsp { get => _enableLsp; set => SetProperty(ref _enableLsp, value); }

    private bool _yoloDangerous;
    /// <summary>
    /// YOLO-DANGEROUS: OpenCode runs every tool (shell, edits, outside-project access)
    /// without asking. Written to opencode.json as a "permission" block.
    /// </summary>
    public bool YoloDangerous { get => _yoloDangerous; set => SetProperty(ref _yoloDangerous, value); }

    private string _claudeCodePath = string.Empty;
    /// <summary>Claude Code settings.json to keep pointed at the loaded model. Empty = off.</summary>
    public string ClaudeCodePath
    {
        get => _claudeCodePath;
        set
        {
            if (SetProperty(ref _claudeCodePath, value))
            {
                ApplyClaudeCodeCommand?.RaiseCanExecuteChanged();
                RestoreClaudeCodeCommand?.RaiseCanExecuteChanged();
                RefreshPushHookStatus();
            }
        }
    }

    private bool _syncClaudeCode = true;
    public bool SyncClaudeCode { get => _syncClaudeCode; set => SetProperty(ref _syncClaudeCode, value); }

    private bool _claudeCodeYolo;
    /// <summary>YOLO-DANGEROUS for Claude Code (permissions.defaultMode = bypassPermissions).</summary>
    public bool ClaudeCodeYolo { get => _claudeCodeYolo; set => SetProperty(ref _claudeCodeYolo, value); }

    private string _kiloPath = string.Empty;
    /// <summary>Kilo config (kilo.json / kilo.jsonc) to keep pointed at the loaded model. Empty = off.</summary>
    public string KiloPath
    {
        get => _kiloPath;
        set
        {
            if (SetProperty(ref _kiloPath, value))
            {
                ApplyKiloCommand?.RaiseCanExecuteChanged();
                UpdateClientStatuses();
                RefreshPushHookStatus();
            }
        }
    }

    private bool _syncKilo = true;
    public bool SyncKilo { get => _syncKilo; set => SetProperty(ref _syncKilo, value); }

    private bool _kiloYolo;
    /// <summary>YOLO-DANGEROUS for Kilo: a permission block that allows every tool.</summary>
    public bool KiloYolo { get => _kiloYolo; set => SetProperty(ref _kiloYolo, value); }

    /// <summary>One allow/ask/deny choice per Kilo tool, shown in Setup.</summary>
    public ObservableCollection<KiloPermissionOption> KiloPermissionOptions { get; } = new();

    private string _kiloCliStatus = "Checking for the Kilo CLI...";
    /// <summary>Whether the Kilo CLI was found (and its version); shown in Setup.</summary>
    public string KiloCliStatus { get => _kiloCliStatus; private set => SetProperty(ref _kiloCliStatus, value); }

    private string _presetIniPath = string.Empty;
    public string PresetIniPath { get => _presetIniPath; set => SetProperty(ref _presetIniPath, value); }

    private bool _writePresetIni = true;
    public bool WritePresetIni { get => _writePresetIni; set => SetProperty(ref _writePresetIni, value); }

    private string _serverStatus = "Idle";
    public string ServerStatus { get => _serverStatus; set => SetProperty(ref _serverStatus, value); }

    // Server output is kept to a bounded window: a long session would otherwise grow the
    // log (and the string rebuilt for the text box) without limit.
    private const int MaxLogLines = 2000;
    private const int MaxLogChars = 256 * 1024;
    private const int MaxLogLineChars = 16 * 1024;
    private const string LogTrimmedNote = "[earlier output trimmed]";

    private readonly Queue<string> _logLines = new();
    private int _logChars;
    private bool _logTrimmed;
    private string? _logTextCache = string.Empty;
    private bool _logChangePending;

    public string LogText => _logTextCache ??= BuildLogText();

    // ---- Lifecycle ---------------------------------------------------------
    public void Initialize()
    {
        _config = _configService.Load();
        ServerPath = _config.LlamaServerPath;
        ModelsFolder = _config.ModelsFolder;
        OpenCodePath = _config.OpenCodePath;
        SyncOpenCode = _config.SyncOpenCodeOnLoad;
        PresetIniPath = _config.PresetIniPath;
        WritePresetIni = _config.WritePresetIni;
        EnableLsp = _config.OpenCodeEnableLsp;
        YoloDangerous = _config.OpenCodeYoloDangerous;
        ClaudeCodePath = _config.ClaudeCodeSettingsPath;
        SyncClaudeCode = _config.SyncClaudeCodeOnLoad;
        ClaudeCodeYolo = _config.ClaudeCodeYoloDangerous;
        KiloPath = _config.KiloConfigPath;
        SyncKilo = _config.SyncKiloOnLoad;
        KiloYolo = _config.KiloYoloDangerous;
        LoadAgentSelection();
        foreach (var option in KiloPermissionOptions)
            option.Selected = _config.KiloPermissions is { } saved && saved.TryGetValue(option.Key, out var action)
                              && KiloPermissions.IsValidAction(action)
                ? action
                : KiloPermissions.NotManaged;
        RefreshKiloCliStatus();
        LoadGitHubSettings();
        LoadPushSettings();
        CheckUpdatesOnStartup = _config.CheckForUpdatesOnStartup;
        LoadClusterSettings();

        var enabledIds = new HashSet<string>(
            _config.EnabledMcpServers ?? McpCatalog.DefaultEnabledIds(), StringComparer.OrdinalIgnoreCase);
        McpServers.Clear();
        foreach (var def in McpCatalog.All)
            McpServers.Add(new McpOption(def, enabledIds.Contains(def.Id)));

        ScanAndMerge();
        // Start with a profile selected so the cluster and Quick tune have something to show.
        SelectedModel ??= Models.FirstOrDefault(m => m.IsConfigured) ?? Models.FirstOrDefault();
        StartTelemetry();
        UpdateService.CleanupAfterUpgrade();
        AppendLog($"LlamaLauncher {VersionText}");
        AppendLog($"Config: {_configService.ConfigPath}");
        if (_configService.LoadWarning is { } loadWarning)
            AppendLog("WARNING: " + loadWarning);
        if (_history?.LoadWarning is { } historyWarning)
            AppendLog("WARNING: " + historyWarning);
        AppendLog(string.IsNullOrWhiteSpace(ModelsFolder)
            ? $"Loaded {Models.Count} profile(s){HiddenNote}. No models folder is set yet: choose it in ⚙ Setup → llama.cpp."
            : $"Loaded {Models.Count} profile(s){HiddenNote}; models folder: {ModelsFolder}.");
        WriteIni(announce: true);
    }

    /// <summary>
    /// Called when the Setup window closes: saves the paths and options edited there and,
    /// if the models folder changed, rescans it so the profile list matches.
    /// </summary>
    public void SaveSetup()
    {
        var folderChanged = !string.Equals(_config.ModelsFolder, ModelsFolder, StringComparison.Ordinal);
        PersistSettings();
        if (folderChanged)
        {
            ScanAndMerge();
            AppendLog($"Models folder changed; rescanned. {Models.Count} profile(s){HiddenNote}.");
        }
    }

    public void Shutdown()
    {
        PersistSettings();
        _launcher.Stop();
        Telemetry.Dispose();
        ShutdownPush();
    }

    private void PersistSettings()
    {
        _config.LlamaServerPath = ServerPath;
        _config.ModelsFolder = ModelsFolder;
        _config.OpenCodePath = OpenCodePath;
        _config.SyncOpenCodeOnLoad = SyncOpenCode;
        _config.PresetIniPath = PresetIniPath;
        _config.WritePresetIni = WritePresetIni;
        _config.OpenCodeEnableLsp = EnableLsp;
        _config.OpenCodeYoloDangerous = YoloDangerous;
        _config.ClaudeCodeSettingsPath = ClaudeCodePath;
        _config.SyncClaudeCodeOnLoad = SyncClaudeCode;
        _config.ClaudeCodeYoloDangerous = ClaudeCodeYolo;
        _config.KiloConfigPath = KiloPath;
        _config.SyncKiloOnLoad = SyncKilo;
        _config.KiloYoloDangerous = KiloYolo;
        SaveAgentSelection();
        _config.KiloPermissions = KiloPermissionOptions
            .Where(o => KiloPermissions.IsValidAction(o.Selected))
            .ToDictionary(o => o.Key, o => o.Selected, StringComparer.Ordinal);
        SaveGitHubSettings();
        SavePushSettings();
        _config.CheckForUpdatesOnStartup = CheckUpdatesOnStartup;
        _config.EnabledMcpServers = McpServers.Where(o => o.IsEnabled).Select(o => o.Id).ToList();
        SaveClusterSettings();
        SaveConfig();
    }

    /// <summary>Persists the JSON config and, when enabled, rewrites the native llama-server INI preset.</summary>
    /// <summary>
    /// Why the last save of the settings file failed, or null when it is saved. While set,
    /// <see cref="HasUnsavedEdits"/> stays true so closing the window asks first.
    /// </summary>
    public string? ConfigSaveError { get; private set; }

    /// <summary>Writes the settings file (and the preset). Returns false when the file couldn't be written.</summary>
    private bool SaveConfig()
    {
        var ok = true;
        try
        {
            _configService.Save(_config);
            ConfigSaveError = null;
        }
        catch (Exception ex)
        {
            // A locked or full disk must not crash the app (several callers are async void),
            // but the failure is remembered so the app isn't closed as if everything was saved.
            ConfigSaveError = $"Could not save settings to {_configService.ConfigPath}: {ex.Message}";
            AppendLog(ConfigSaveError);
            ok = false;
        }
        WriteIni(announce: false);
        return ok;
    }

    private string ResolveIniPath()
        => string.IsNullOrWhiteSpace(PresetIniPath)
            ? Path.Combine(_configService.DataDirectory, "config.ini")
            : PresetIniPath.Trim();

    private string _lastIniWarnings = string.Empty;
    private bool _iniWaitingForProbe;
    private bool _iniAnnouncePending;

    /// <summary>
    /// Rewrites the llama-server INI preset (only when its content changed). The preset depends
    /// on which flags the llama-server build accepts, found by running <c>llama-server --help</c>
    /// (up to 15 s the first time per executable). That never runs on the UI thread: until the
    /// answer is in, the write waits for it and happens as soon as it arrives.
    /// </summary>
    private void WriteIni(bool announce)
    {
        if (!WritePresetIni) return;

        var serverPath = _config.LlamaServerPath;
        if (!ServerCapabilities.TryGetCached(serverPath, out _))
        {
            _iniAnnouncePending |= announce;
            if (_iniWaitingForProbe) return;
            _iniWaitingForProbe = true;
            ServerCapabilities.DetectAsync(serverPath).ContinueWith(_ => Dispatch(() =>
            {
                _iniWaitingForProbe = false;
                var pendingAnnounce = _iniAnnouncePending;
                _iniAnnouncePending = false;
                WriteIni(pendingAnnounce);
            }), TaskScheduler.Default);
            return;
        }

        var caps = ServerCapabilities.Detect(serverPath, out var capsWarning); // cached: instant
        var path = ResolveIniPath();
        try
        {
            var count = _presetIni.Write(_config, path, caps, capsWarning, out var changed);
            if (announce)
                AppendLog(changed
                    ? $"Wrote llama-server preset ({count} model(s)): {path}"
                    : $"llama-server preset is up to date ({count} model(s)): {path}");

            // The INI is rewritten on every save; repeat its warnings only when they change.
            var warnings = string.Join("\n", _presetIni.Warnings);
            if (warnings.Length > 0 && (announce || !string.Equals(warnings, _lastIniWarnings, StringComparison.Ordinal)))
            {
                foreach (var w in _presetIni.Warnings)
                    AppendLog("Preset: " + w);
            }
            _lastIniWarnings = warnings;
        }
        catch (Exception ex)
        {
            AppendLog($"Could not write llama-server preset: {ex.Message}");
        }
    }

    /// <summary>
    /// Extracts the selected model's embedded chat template, strips the strict
    /// message-order guards that break tool-calling, writes the patched template
    /// into a "templates" folder, and points the profile at it.
    /// </summary>
    private void FixTemplate()
    {
        if (Editor is null || string.IsNullOrWhiteSpace(Editor.FileName))
            return;

        var ggufPath = Path.Combine(ModelsFolder, Editor.FileName);
        var slug = MakeTemplateSlug(Editor.ProfileName, Editor.FileName);
        var outputPath = Path.Combine(_configService.DataDirectory, "templates", slug + ".jinja");

        var result = _chatTemplate.PatchModelTemplate(ggufPath, outputPath);
        if (result.Ok)
        {
            Editor.ChatTemplateFile = result.OutputPath!;
            AppendLog($"Chat template: {result.Message} -> {result.OutputPath}");
            AppendLog("Save the profile to keep this override.");
        }
        else
        {
            AppendLog($"Chat template fix failed: {result.Message}");
        }
    }

    private static string MakeTemplateSlug(string profileName, string fileName)
    {
        var basis = !string.IsNullOrWhiteSpace(profileName)
            ? profileName
            : Path.GetFileNameWithoutExtension(fileName);
        var chars = basis.Select(c => char.IsLetterOrDigit(c) || c is '-' or '.' ? c : '-').ToArray();
        var slug = new string(chars).Trim('-', '.');
        return string.IsNullOrEmpty(slug) ? "template" : slug;
    }


    // ---- Core logic --------------------------------------------------------
    private void ScanAndMerge()
    {
        var files = _scanner.Scan(_config.ModelsFolder);
        _onDisk = new HashSet<string>(files, StringComparer.OrdinalIgnoreCase);

        // Which files already have at least one profile pointing at them?
        var referenced = new HashSet<string>(
            _config.Models.Values.Select(c => c.FileName),
            StringComparer.OrdinalIgnoreCase);

        var added = false;
        foreach (var file in files)
        {
            if (!referenced.Contains(file))
            {
                var name = MakeUniqueKey(file);
                _config.Models[name] = new ModelConfig
                {
                    ProfileName = name,
                    FileName = file,
                    Alias = SuggestAlias(file),
                    IsConfigured = false
                };
                referenced.Add(file);
                added = true;
            }
        }

        if (added) SaveConfig();

        RebuildList();
    }

    private void RebuildList(string? selectProfile = null)
    {
        var target = selectProfile ?? _selectedModel?.ProfileName;

        Models.Clear();
        HiddenProfileCount = 0;
        foreach (var cfg in _config.Models.Values
                     .OrderBy(c => c.FileName, StringComparer.OrdinalIgnoreCase)
                     .ThenBy(c => c.ProfileName, StringComparer.OrdinalIgnoreCase))
        {
            // Profiles for models that aren't downloaded stay in the JSON (ready for when
            // the file appears) but aren't listed.
            if (!_onDisk.Contains(cfg.FileName))
            {
                HiddenProfileCount++;
                continue;
            }

            Models.Add(new ModelListItem(cfg.ProfileName, cfg.FileName, cfg.IsConfigured));
        }

        if (target is not null)
            SelectedModel = Models.FirstOrDefault(m => m.ProfileName == target);

        RefreshGarage();
    }

    // ---- Unsaved edits ----------------------------------------------------------
    // Switching tiles used to rebuild the editor from the saved profile, silently dropping
    // edits. Now a dirty editor is parked as a draft per profile and comes back (still
    // unsaved) when that profile is selected again; Undo discards it, and closing the window
    // asks what to do with any that are left.

    /// <summary>Profile key the current editor was built for (null when none, or once its edits are settled).</summary>
    private string? _editorKey;
    private readonly Dictionary<string, ModelConfig> _drafts = new(StringComparer.Ordinal);

    /// <summary>True when any profile has edits that haven't been saved.</summary>
    public bool HasUnsavedEdits => Editor is { IsDirty: true } || _drafts.Count > 0 || ConfigSaveError is not null;

    /// <summary>Profile names with unsaved edits, for the close prompt.</summary>
    public IReadOnlyList<string> UnsavedProfileNames
    {
        get
        {
            var names = new List<string>(_drafts.Keys);
            if (Editor is { IsDirty: true } && _editorKey is not null && !names.Contains(_editorKey))
                names.Add(_editorKey);
            names.Sort(StringComparer.OrdinalIgnoreCase);
            if (ConfigSaveError is not null)
                names.Add("(the settings file itself: the last save failed)");
            return names;
        }
    }

    private void StashEditorDraft()
    {
        if (_editor is { IsDirty: true } editor && _editorKey is not null && _config.Models.ContainsKey(_editorKey))
            _drafts[_editorKey] = editor.ToModel();
    }

    /// <summary>
    /// Saves every profile with unsaved edits (used when closing the window). Returns false when
    /// the settings file couldn't be written (<see cref="ConfigSaveError"/> says why); the edits
    /// are then still in memory and <see cref="HasUnsavedEdits"/> stays true.
    /// </summary>
    public bool SaveAllUnsavedEdits()
    {
        StashEditorDraft();
        _editorKey = null;
        foreach (var (key, draft) in _drafts.ToList())
        {
            if (!_config.Models.ContainsKey(key)) continue;
            draft.IsConfigured = true;
            var newKey = string.IsNullOrWhiteSpace(draft.ProfileName) ? key : draft.ProfileName.Trim();
            if (!string.Equals(newKey, key, StringComparison.Ordinal))
            {
                newKey = MakeUniqueKey(newKey, exclude: key);
                _config.Models.Remove(key);
                _history?.Rename(key, newKey);
            }
            draft.ProfileName = newKey;
            _config.Models[newKey] = draft;
            AppendLog($"Saved profile \"{newKey}\".");
        }
        _drafts.Clear();
        var saved = SaveConfig();
        // The editor's edits are in the config now; it no longer differs from what is saved.
        if (saved && Editor is not null) Editor.IsDirty = false;
        return saved;
    }

    private void BuildEditor()
    {
        StashEditorDraft();

        if (_selectedModel is not null &&
            _config.Models.TryGetValue(_selectedModel.ProfileName, out var cfg))
        {
            var key = _selectedModel.ProfileName;
            var hasDraft = _drafts.Remove(key, out var draft);
            var editor = new ModelConfigViewModel(hasDraft ? draft! : cfg.Clone());
            if (hasDraft) editor.IsDirty = true;
            editor.LayerCount = LayerCountFor(cfg.FileName);
            editor.PropertyChanged += OnEditorPropertyChanged;
            _editorKey = key;
            Editor = editor;
            if (hasDraft) AppendLog($"\"{key}\" has unsaved edits (Save keeps them, Undo discards them).");
        }
        else
        {
            _editorKey = null;
            Editor = null;
        }
        OnEditorChanged();
    }

    private void OnEditorPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(ModelConfigViewModel.IsDirty)
            or nameof(ModelConfigViewModel.IsConfigured))
        {
            RaiseCommands();
        }
        OnEditorChanged();
    }

    private void Save()
    {
        if (Editor is null || _selectedModel is null) return;

        var oldKey = _selectedModel.ProfileName;
        var model = Editor.ToModel();
        model.IsConfigured = true;
        // These edits are being saved: don't park them as a draft when the list is rebuilt.
        _drafts.Remove(oldKey);
        _editorKey = null;

        // Resolve the (possibly renamed) profile key, keeping it unique.
        var newKey = string.IsNullOrWhiteSpace(model.ProfileName)
            ? model.FileName
            : model.ProfileName.Trim();
        if (!string.Equals(newKey, oldKey, StringComparison.Ordinal))
            newKey = MakeUniqueKey(newKey, exclude: oldKey);
        model.ProfileName = newKey;

        if (!string.Equals(newKey, oldKey, StringComparison.Ordinal))
        {
            _config.Models.Remove(oldKey);
            _history?.Rename(oldKey, newKey);
        }
        _config.Models[newKey] = model;
        SaveConfig();

        RebuildList(selectProfile: newKey);
        AppendLog($"Saved profile \"{newKey}\".");
        RaiseCommands();
    }

    private void Cancel()
    {
        // Discard edits by reloading from the stored config (and forget any parked draft).
        if (_editorKey is not null) _drafts.Remove(_editorKey);
        _editorKey = null;
        BuildEditor();
        RaiseCommands();
    }

    /// <summary>Load saves first when the profile has unsaved or first-time settings.</summary>
    private bool CanLoad()
        => !_starting && !_stopping && !_syncingAgents
           && Editor is not null
           && _selectedModel is not null && _onDisk.Contains(_selectedModel.FileName);

    /// <summary>
    /// Set by the view to confirm (and warn about) rewriting agent config files before a
    /// sync runs. Arguments: the files that will be written (one per line), then a
    /// summary of what will change. Returns true to proceed. Null = proceed without a prompt.
    /// </summary>
    public Func<string, string, System.Threading.Tasks.Task<bool>>? ConfirmConfigSync { get; set; }

    /// <summary>Snapshot of the current MCP and LSP selections for the sync service.</summary>
    private OpenCodeFeatures BuildFeatures()
        => new(McpCatalog.All,
               new HashSet<string>(McpServers.Where(o => o.IsEnabled).Select(o => o.Id),
                                   StringComparer.OrdinalIgnoreCase),
               EnableLsp,
               YoloDangerous);

    /// <summary>Human-readable summary of the agent tools that will be written.</summary>
    private string DescribeFeatures()
    {
        var names = McpServers.Where(o => o.IsEnabled).Select(o => o.DisplayName).ToList();
        var mcp = names.Count == 0 ? "none" : string.Join(", ", names);
        var yolo = YoloDangerous
            ? "ON - every tool runs without asking (shell, edits, outside-project access)"
            : "off";
        return $"MCP servers enabled: {mcp}\nLSP: {(EnableLsp ? "on" : "off")}\nYOLO-DANGEROUS: {yolo}";
    }

    /// <summary>Writes only the MCP and LSP selections to opencode.json (no model change).</summary>
    private async void ApplyOpenCodeFeatures()
    {
        if (!UseOpenCode)
        {
            AppendLog("OpenCode: not picked under Coding agents in Setup; nothing written.");
            return;
        }

        if (string.IsNullOrWhiteSpace(OpenCodePath))
        {
            AppendLog("OpenCode: set the opencode.json path first.");
            return;
        }

        try
        {
            PersistSettings();
            // Same preview and confirmation a Load shows before it touches agent configs.
            var proceed = ConfirmConfigSync is null ||
                          await ConfirmConfigSync(OpenCodePath, "OpenCode (agent tools only, model unchanged)\n" + DescribeFeatures());
            if (!proceed)
            {
                AppendLog("OpenCode: update skipped (declined).");
                return;
            }

            var result = _openCode.ApplyFeatures(OpenCodePath, BuildFeatures());
            AppendLog("OpenCode: " + result.Message);
            if (result.Changed && result.Wrote)
                AppendLog("OpenCode: restart OpenCode to load the new tools.");
        }
        catch (Exception ex)
        {
            // async void: an escaping exception would end the process.
            AppendLog($"OpenCode: update failed: {ex.Message}");
        }
    }

    /// <summary>Summary of what the Claude Code sync writes for <paramref name="cfg"/>.</summary>
    private string DescribeClaudeCode(ModelConfig cfg)
        => $"Claude Code: model {cfg.Alias}, context {cfg.ContextSize}, " +
           $"max output {ClaudeCodeSyncService.DefaultOutput(cfg.ContextSize)}\n" +
           $"Claude Code YOLO-DANGEROUS: {(ClaudeCodeYolo ? "ON - bypassPermissions, every tool runs without asking" : "off")}";

    private void SyncClaudeCodeFor(ModelConfig cfg)
    {
        var result = _claudeCode.Sync(ClaudeCodePath, cfg.Alias, cfg.ContextSize, cfg.Host, cfg.Port,
                                      ClaudeCodeYolo);
        AppendLog("Claude Code: " + result.Message);
        ClaudeCodeStatus = result.Changed ? $"Pointed at {cfg.Alias}" : "Not synced: " + result.Message;
        if (result.Changed && result.Wrote)
            AppendLog("Claude Code: restart claude (or start a new session) to pick up the model.");
    }

    /// <summary>The configured profile Apply targets: the running one, else the selection.</summary>
    private ModelConfig? ClaudeCodeTarget()
    {
        var key = _runningProfile ?? _selectedModel?.ProfileName;
        return key is not null && _config.Models.TryGetValue(key, out var cfg) && cfg.IsConfigured
            ? cfg
            : null;
    }

    private bool CanApplyClaudeCode()
        => ClaudeCodeReady && ClaudeCodeTarget() is not null;

    /// <summary>Points Claude Code at the running (or selected) profile without relaunching.</summary>
    private async void ApplyClaudeCode()
    {
        if (!UseClaudeCode)
        {
            AppendLog("Claude Code: not picked under Coding agents in Setup; nothing written.");
            return;
        }

        var cfg = ClaudeCodeTarget();
        if (cfg is null)
        {
            AppendLog("Claude Code: select a saved profile first.");
            return;
        }

        try
        {
            PersistSettings();
            var proceed = ConfirmConfigSync is null ||
                          await ConfirmConfigSync(ClaudeCodePath, DescribeClaudeCode(cfg));
            if (proceed)
                SyncClaudeCodeFor(cfg);
            else
                AppendLog("Claude Code: update skipped (declined).");
        }
        catch (Exception ex)
        {
            // async void: an escaping exception would end the process.
            AppendLog($"Claude Code: update failed: {ex.Message}");
        }
    }

    /// <summary>Removes the local-model settings so Claude Code uses Anthropic again.</summary>
    private async void RestoreClaudeCode()
    {
        try
        {
            PersistSettings();
            var proceed = ConfirmConfigSync is null ||
                          await ConfirmConfigSync(ClaudeCodePath,
                              "Claude Code: remove the local-model settings (server URL, model names, context) " +
                              "and LlamaLauncher's YOLO-DANGEROUS mode, so Claude Code uses Anthropic again.");
            if (!proceed)
            {
                AppendLog("Claude Code: restore skipped (declined).");
                return;
            }

            var result = _claudeCode.Restore(ClaudeCodePath);
            AppendLog("Claude Code: " + result.Message);
            ClaudeCodeStatus = result.Changed ? "Using Anthropic (restored)" : "Not restored: " + result.Message;
        }
        catch (Exception ex)
        {
            AppendLog($"Claude Code: restore failed: {ex.Message}");
        }
    }

    // ---- Kilo --------------------------------------------------------------------------

    private void RefreshKiloCliStatus()
    {
        _ = Task.Run(() =>
        {
            try
            {
                var installed = _kiloCli.IsInstalled;
                var version = installed ? _kiloCli.Version : null;
                Dispatch(() => KiloCliStatus = !installed
                    ? "Kilo CLI not found: configs are written without Kilo validating them first."
                    : version is null
                        ? "Kilo CLI found (version unknown): configs are checked by Kilo before writing."
                        : $"Kilo CLI {version} found: configs are checked by Kilo before writing.");
            }
            catch (Exception ex)
            {
                // Fire-and-forget: without this the status would stay on "Checking..." for good.
                Dispatch(() => KiloCliStatus = $"Could not check for the Kilo CLI ({ex.Message}).");
            }
        });
    }

    /// <summary>Snapshot of the MCP and permission selections for the Kilo sync service.</summary>
    private KiloFeatures BuildKiloFeatures()
        => new(McpCatalog.All,
               new HashSet<string>(McpServers.Where(o => o.IsEnabled).Select(o => o.Id),
                                   StringComparer.OrdinalIgnoreCase),
               KiloYolo,
               KiloPermissionOptions
                   .Where(o => KiloPermissions.IsValidAction(o.Selected))
                   .ToDictionary(o => o.Key, o => o.Selected, StringComparer.Ordinal));

    private string DescribeKiloFeatures()
    {
        var names = McpServers.Where(o => o.IsEnabled).Select(o => o.DisplayName).ToList();
        var mcp = names.Count == 0 ? "none" : string.Join(", ", names);
        var perms = KiloPermissionOptions.Where(o => KiloPermissions.IsValidAction(o.Selected)).ToList();
        var permText = KiloYolo
            ? "YOLO-DANGEROUS ON - every tool runs without asking (shell, edits, outside-project access)"
            : perms.Count == 0
                ? "unchanged"
                : string.Join(", ", perms.Select(o => $"{o.Key}={o.Selected}"));
        return $"MCP servers enabled: {mcp}\nPermissions: {permText}";
    }

    private string DescribeKilo(ModelConfig cfg)
    {
        var imageNote = ExtraArgs.HasVision(cfg.ExtraArgs, ModelsFolder) ? ", image input" : string.Empty;
        return $"Kilo: model {cfg.Alias} (context {cfg.ContextSize}{imageNote})\n{DescribeKiloFeatures()}";
    }

    /// <summary>Writes the Kilo config for <paramref name="cfg"/> off the UI thread (it runs kilo config check).</summary>
    private async Task SyncKiloForAsync(ModelConfig cfg)
    {
        var path = KiloPath;
        var features = BuildKiloFeatures();
        var vision = ExtraArgs.HasVision(cfg.ExtraArgs, ModelsFolder);
        var result = await Task.Run(() => _kilo.Sync(path, cfg.Alias, cfg.ProfileName, cfg.ContextSize,
                                                     cfg.Host, cfg.Port, features, vision: vision));
        AppendLog("Kilo: " + result.Message);
        var warned = result.Message.Contains("WARNING", StringComparison.Ordinal);
        KiloStatus = !result.Ok
            ? "Not synced: " + result.Message
            : (result.Wrote ? $"Synced, context {cfg.ContextSize:N0}" : "Already up to date") +
              (warned ? " (with warnings: see the log)" : string.Empty);
        if (result.Wrote)
            AppendLog("Kilo: restart Kilo (or start a new session) to pick up the model.");
    }

    private bool CanApplyKilo()
        => KiloReady && ClaudeCodeTarget() is not null;

    /// <summary>Points Kilo at the running (or selected) profile without relaunching the server.</summary>
    private async void ApplyKilo()
    {
        if (!UseKilo)
        {
            AppendLog("Kilo: not picked under Coding agents in Setup; nothing written.");
            return;
        }

        var cfg = ClaudeCodeTarget(); // same rule as Claude Code: the running profile, else the selection
        if (cfg is null)
        {
            AppendLog("Kilo: select a saved profile first.");
            return;
        }

        try
        {
            PersistSettings();
            var proceed = ConfirmConfigSync is null ||
                          await ConfirmConfigSync(KiloPath, DescribeKilo(cfg));
            if (proceed)
                await SyncKiloForAsync(cfg);
            else
                AppendLog("Kilo: update skipped (declined).");
        }
        catch (Exception ex)
        {
            // async void: an escaping exception would end the process.
            AppendLog($"Kilo: update failed: {SecretMask.Mask(ex.Message)}");
        }
    }

    /// <summary>Writes only the MCP and permission selections to the Kilo config (no model change).</summary>
    private async void ApplyKiloFeatures()
    {
        if (!UseKilo)
        {
            AppendLog("Kilo: not picked under Coding agents in Setup; nothing written.");
            return;
        }

        if (string.IsNullOrWhiteSpace(KiloPath))
        {
            AppendLog("Kilo: set the Kilo config path in Setup first.");
            return;
        }

        try
        {
            PersistSettings();
            // Same preview and confirmation as OpenCode's "Apply tools" (this can switch on YOLO-DANGEROUS).
            var proceed = ConfirmConfigSync is null ||
                          await ConfirmConfigSync(KiloPath, "Kilo (agent tools and permissions only, model unchanged)\n" +
                                                            DescribeKiloFeatures());
            if (!proceed)
            {
                AppendLog("Kilo: update skipped (declined).");
                return;
            }

            var path = KiloPath;
            var features = BuildKiloFeatures();
            var result = await Task.Run(() => _kilo.ApplyFeatures(path, features));
            AppendLog("Kilo: " + result.Message);
            if (result.Wrote)
                AppendLog("Kilo: restart Kilo to load the new tools.");
        }
        catch (Exception ex)
        {
            AppendLog($"Kilo: update failed: {SecretMask.Mask(ex.Message)}");
        }
    }

    /// <summary>True while a Load is stopping the old server and starting the new one.</summary>
    private bool _starting;

    /// <summary>
    /// True while a finished Load is still updating the coding agents' configs. A second Load
    /// then waits, so the first load's sync can't write its model into the agents after the
    /// second one's.
    /// </summary>
    private bool _syncingAgents;

    private async void LoadModel()
    {
        if (_starting || _stopping || _syncingAgents || Editor is null || _selectedModel is null) return;

        var started = false;
        try
        {
            // Quick tune and the tune sheet edit the profile; Load keeps those edits.
            if (!Editor.IsConfigured || Editor.IsDirty)
            {
                Save();
                if (Editor is null || _selectedModel is null) return;
            }

            if (!_config.Models.TryGetValue(_selectedModel.ProfileName, out var cfg))
                return;

            PersistSettings();

            ServerStatus = $"Starting {cfg.ProfileName}...";
            AppendLog($"Launching \"{cfg.ProfileName}\" ({cfg.FileName}) ...");

            // Off the UI thread: Start waits for the previous server to exit (so its GPU memory
            // is free) and may run llama-server --help the first time; neither should freeze the window.
            var serverPath = ServerPath;
            var modelsFolder = ModelsFolder;
            _starting = true;
            RaiseCommands();
            try
            {
                await Task.Run(() => _launcher.Start(serverPath, cfg, modelsFolder));
            }
            finally
            {
                _starting = false;
            }
            started = true;

            if (!_launcher.IsRunning)
            {
                // It died during start-up. Its Exited handler also reports the code (it may
                // already have run while we awaited); either way don't mark it running or touch
                // agent configs. Any server it replaced was stopped by Start, so clear that too.
                if (ServerStatus.StartsWith("Starting ", StringComparison.Ordinal))
                    ServerStatus = "Exited during start-up";
                AppendLog($"\"{cfg.ProfileName}\" exited during start-up; agent configs were not updated.");
                _runningProfile = null;
                Telemetry.OnServerStopped();
                OnRunningProfileChanged();
                RaiseCommands();
                return;
            }

            ServerStatus = $"Running: {cfg.ProfileName}";
            _runningProfile = cfg.ProfileName;
            Telemetry.OnServerStarted(cfg.Clone(), MonitoredGpusFor(cfg));
            OnRunningProfileChanged();

            _syncingAgents = true;
            RaiseCommands();
            try
            {
                await SyncAgentsAfterLoadAsync(cfg);
            }
            finally
            {
                _syncingAgents = false;
                RaiseCommands();
            }
        }
        catch (Exception ex) when (!started)
        {
            AppendLog($"Failed to start server: {ex.Message}");
            if (_launcher.IsRunning && _runningProfile is not null)
            {
                // Start checks the exe and model file before stopping anything, so the server
                // that was running is still up: keep showing it.
                ServerStatus = $"Running: {_runningProfile} (switch failed)";
            }
            else
            {
                ServerStatus = "Error";
                _runningProfile = null;
                Telemetry.OnServerStopped();
                OnRunningProfileChanged();
            }
        }
        catch (Exception ex)
        {
            // The server is up; only the agent config sync afterwards went wrong.
            AppendLog($"Agent config sync failed: {ex.Message}");
        }

        RaiseCommands();
    }

    /// <summary>True while Stop is waiting for llama-server to exit.</summary>
    private bool _stopping;

    /// <summary>For commands: starts <see cref="StopServerAsync"/> (which never throws) without waiting.</summary>
    private void StopServer() => _ = StopServerAsync();

    /// <summary>
    /// Stops the server off the UI thread: the launcher kills it and waits up to 5 s for it to
    /// exit, which a process stuck in the GPU driver can use up, and the window must not freeze
    /// meanwhile. Load, Stop and Delete stay disabled until it is done. Never throws.
    /// </summary>
    private async Task StopServerAsync()
    {
        if (_stopping) return;
        _stopping = true;
        ServerStatus = "Stopping...";
        RaiseCommands();
        try
        {
            await Task.Run(() => _launcher.Stop());
        }
        catch (Exception ex)
        {
            AppendLog($"Stopping the server failed: {ex.Message}");
        }
        finally
        {
            _stopping = false;
        }

        _runningProfile = null;
        ServerStatus = "Stopped";
        AppendLog("[server stopped]");
        Telemetry.OnServerStopped();
        OnRunningProfileChanged();
        RaiseCommands();
    }

    private void DuplicateProfile()
    {
        if (_selectedModel is null) return;
        if (!_config.Models.TryGetValue(_selectedModel.ProfileName, out var src)) return;

        var copy = src.Clone();
        copy.ProfileName = MakeUniqueKey($"{src.ProfileName} (copy)");
        _config.Models[copy.ProfileName] = copy;
        SaveConfig();

        RebuildList(selectProfile: copy.ProfileName);
        AppendLog($"Duplicated profile as \"{copy.ProfileName}\".");
        RaiseCommands();
    }

    /// <summary>
    /// Set by the view to ask a yes/no question: title, message, text of the "yes" button.
    /// Returns true to go ahead. Null = go ahead without asking.
    /// </summary>
    public Func<string, string, string, System.Threading.Tasks.Task<bool>>? ConfirmAction { get; set; }

    private async void DeleteProfile()
    {
        try
        {
            if (_selectedModel is null) return;
            var key = _selectedModel.ProfileName;
            var isRunning = string.Equals(_runningProfile, key, StringComparison.Ordinal) && _launcher.IsRunning;

            // Deleting drops the profile's settings and its saved speed/memory history; it can't be undone.
            var message = $"Delete the profile \"{key}\"? Its settings and saved run history (best speed, " +
                          "measured memory) are removed. The model file itself is not deleted.";
            if (isRunning) message += "\n\nThis profile is running; its server will be stopped first.";
            if (ConfirmAction is not null && !await ConfirmAction("Delete profile?", message, "Delete"))
                return;

            // The selection may have changed while the dialog was open.
            if (!_config.Models.ContainsKey(key)) return;

            if (string.Equals(_runningProfile, key, StringComparison.Ordinal))
            {
                // Otherwise the server keeps running with no tile (and no Stop button) left for it.
                await StopServerAsync();
            }

            if (_config.Models.Remove(key))
            {
                _drafts.Remove(key);
                if (string.Equals(_editorKey, key, StringComparison.Ordinal)) _editorKey = null;
                _history?.Delete(key);
                SaveConfig();
                // If the file is still on disk with no remaining profile, scan re-adds a NEW one.
                ScanAndMerge();
                AppendLog($"Deleted profile \"{key}\".");
            }
            RaiseCommands();
        }
        catch (Exception ex)
        {
            // async void: an escaping exception would end the process.
            AppendLog($"Delete failed: {ex.Message}");
        }
    }

    private void RescanAndSavePaths()
    {
        PersistSettings();
        ScanAndMerge();
        AppendLog($"Rescanned. {Models.Count} profile(s){HiddenNote}.");
    }

    private string MakeUniqueKey(string baseName, string? exclude = null)
    {
        baseName = string.IsNullOrWhiteSpace(baseName) ? "profile" : baseName.Trim();
        if (!_config.Models.ContainsKey(baseName)
            || string.Equals(baseName, exclude, StringComparison.Ordinal))
            return baseName;

        for (var i = 2; ; i++)
        {
            var candidate = $"{baseName} ({i})";
            if (!_config.Models.ContainsKey(candidate)) return candidate;
        }
    }

    private static string SuggestAlias(string fileName)
        => Path.GetFileNameWithoutExtension(fileName);

    private void RaiseCommands()
    {
        SaveCommand.RaiseCanExecuteChanged();
        CancelCommand.RaiseCanExecuteChanged();
        LoadCommand.RaiseCanExecuteChanged();
        StopCommand.RaiseCanExecuteChanged();
        StartStopCommand?.RaiseCanExecuteChanged();
        SaveAndLoadCommand?.RaiseCanExecuteChanged();
        DuplicateCommand.RaiseCanExecuteChanged();
        DeleteProfileCommand.RaiseCanExecuteChanged();
        FixTemplateCommand.RaiseCanExecuteChanged();
        ApplyClaudeCodeCommand.RaiseCanExecuteChanged();
        ApplyKiloCommand.RaiseCanExecuteChanged();
        RestoreClaudeCodeCommand.RaiseCanExecuteChanged();
    }

    /// <summary>
    /// For the view's async void event handlers (clipboard, file pickers): logs a failure
    /// instead of letting it escape, which would end the process.
    /// </summary>
    public void ReportUiError(string action, Exception ex)
        => AppendLog($"{action} failed: {ex.Message}");

    private void AppendLog(string line)
    {
        if (line.Length > MaxLogLineChars)
            line = line[..MaxLogLineChars] + " [line truncated]";

        _logLines.Enqueue(line);
        _logChars += line.Length + 1;
        while (_logLines.Count > MaxLogLines || _logChars > MaxLogChars)
        {
            _logChars -= _logLines.Dequeue().Length + 1;
            _logTrimmed = true;
        }

        _logTextCache = null;
        RaiseLogChanged();
        if (!string.IsNullOrWhiteSpace(line)) LastLogLine = line.Trim();
    }

    private void ClearLog()
    {
        _logLines.Clear();
        _logChars = 0;
        _logTrimmed = false;
        _logTextCache = string.Empty;
        RaiseLogChanged();
    }

    private string BuildLogText()
    {
        var text = string.Join("\n", _logLines);
        return _logTrimmed ? LogTrimmedNote + "\n" + text : text;
    }

    /// <summary>
    /// Coalesces LogText notifications: a burst of server output (hundreds of lines while
    /// a model loads) re-renders the log once per dispatcher pass, not once per line.
    /// </summary>
    private void RaiseLogChanged()
    {
        if (_logChangePending) return;
        _logChangePending = true;
        Dispatcher.UIThread.Post(() =>
        {
            _logChangePending = false;
            OnPropertyChanged(nameof(LogText));
        }, DispatcherPriority.Background);
    }

    private static void Dispatch(Action action)
    {
        if (Dispatcher.UIThread.CheckAccess())
            action();
        else
            Dispatcher.UIThread.Post(action);
    }
}
