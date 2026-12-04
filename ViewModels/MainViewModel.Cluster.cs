using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using LlamaLauncher.Models;
using LlamaLauncher.Mvvm;
using LlamaLauncher.Services;

namespace LlamaLauncher.ViewModels;

/// <summary>
/// The 2.2 main window: the live gauge cluster, Quick tune, the Garage, the tune sheet
/// and the collapsible server output bar.
/// </summary>
public sealed partial class MainViewModel
{
    private static readonly int[] RefreshChoicesMs = { 250, 500, 1000 };
    private static readonly double[] SmoothingChoices = { 0, 1, 2, 4 };

    private RunHistoryService? _history;
    private bool _ggufLoading;
    private ServerCapabilities _caps = ServerCapabilities.Legacy;
    private string _capsForPath = string.Empty;

    public TelemetryViewModel Telemetry { get; } = new();

    public RelayCommand StartStopCommand { get; private set; } = null!;
    public RelayCommand SaveAndLoadCommand { get; private set; } = null!;
    public RelayCommand OpenTuneSheetCommand { get; private set; } = null!;
    public RelayCommand CloseTuneSheetCommand { get; private set; } = null!;
    public RelayCommand ToggleLogCommand { get; private set; } = null!;
    public RelayCommand ClearHistoryCommand { get; private set; } = null!;

    private void InitializeClusterCommands()
    {
        StartStopCommand = new RelayCommand(_ =>
        {
            if (IsSelectedRunning) StopServer();
            else LoadModel();
        }, _ => !_starting && !_stopping && (IsSelectedRunning || CanLoad()));

        SaveAndLoadCommand = new RelayCommand(_ =>
        {
            IsTuneSheetOpen = false;
            LoadModel();
        }, _ => CanLoad());

        OpenTuneSheetCommand = new RelayCommand(_ => IsTuneSheetOpen = true, _ => Editor is not null);
        CloseTuneSheetCommand = new RelayCommand(_ => IsTuneSheetOpen = false);
        ToggleLogCommand = new RelayCommand(_ => IsLogExpanded = !IsLogExpanded);
        ClearHistoryCommand = new RelayCommand(_ =>
        {
            _history?.Clear();
            AppendLog("Cleared saved run history (best speeds and measured memory).");
            RefreshGarage();
        });

        Telemetry.BestFor = profile =>
            RememberBestTps && _history?.Get(profile) is { BestGenTps: > 0 } s ? s.BestGenTps : double.NaN;
        Telemetry.RequestFinished = OnRequestFinished;
        Telemetry.PeakVramMeasured = OnPeakVramMeasured;
        Telemetry.GpuTotalChanged += () => Dispatch(OnRigChanged);
        Telemetry.PropertyChanged += OnTelemetryPropertyChanged;
    }

    // ---- Settings (Setup window) ------------------------------------------------

    private int _telemetryRefreshIndex = 1;
    /// <summary>0 = 0.25 s, 1 = 0.5 s, 2 = 1 s.</summary>
    public int TelemetryRefreshIndex
    {
        get => _telemetryRefreshIndex;
        set
        {
            if (value < 0 || value >= RefreshChoicesMs.Length) return;
            if (SetProperty(ref _telemetryRefreshIndex, value)) ApplyTelemetrySettings();
        }
    }

    private int _smoothingIndex = 2;
    /// <summary>0 = off, 1 = 1 s, 2 = 2 s, 3 = 4 s.</summary>
    public int SmoothingIndex
    {
        get => _smoothingIndex;
        set
        {
            if (value < 0 || value >= SmoothingChoices.Length) return;
            if (SetProperty(ref _smoothingIndex, value)) ApplyTelemetrySettings();
        }
    }

    private bool _rememberBestTps = true;
    public bool RememberBestTps { get => _rememberBestTps; set => SetProperty(ref _rememberBestTps, value); }

    private void LoadClusterSettings()
    {
        _history = new RunHistoryService(_configService.DataDirectory);
        _telemetryRefreshIndex = NearestIndex(RefreshChoicesMs.Select(v => (double)v).ToArray(), _config.TelemetryRefreshMs);
        _smoothingIndex = NearestIndex(SmoothingChoices, _config.TelemetrySmoothingSeconds);
        _rememberBestTps = _config.RememberBestTps;
        OnPropertyChanged(nameof(TelemetryRefreshIndex));
        OnPropertyChanged(nameof(SmoothingIndex));
        OnPropertyChanged(nameof(RememberBestTps));
        LoadGpuSettings();
        UpdateClientStatuses();
    }

    private void SaveClusterSettings()
    {
        _config.TelemetryRefreshMs = RefreshChoicesMs[_telemetryRefreshIndex];
        _config.TelemetrySmoothingSeconds = SmoothingChoices[_smoothingIndex];
        _config.RememberBestTps = _rememberBestTps;
        SaveGpuSettings();
        UpdateClientStatuses();
    }

    private void StartTelemetry() => ApplyTelemetrySettings();

    private void ApplyTelemetrySettings()
        => Telemetry.Configure(RefreshChoicesMs[_telemetryRefreshIndex], SmoothingChoices[_smoothingIndex]);

    private static int NearestIndex(double[] choices, double value)
    {
        var best = 0;
        for (var i = 1; i < choices.Length; i++)
            if (Math.Abs(choices[i] - value) < Math.Abs(choices[best] - value)) best = i;
        return best;
    }

    // ---- Panels ---------------------------------------------------------------------

    private bool _isTuneSheetOpen;
    public bool IsTuneSheetOpen
    {
        get => _isTuneSheetOpen;
        set
        {
            if (SetProperty(ref _isTuneSheetOpen, value) && value) UpdateCommandPreview();
        }
    }

    private bool _isLogExpanded;
    public bool IsLogExpanded { get => _isLogExpanded; set => SetProperty(ref _isLogExpanded, value); }

    private string _lastLogLine = string.Empty;
    public string LastLogLine { get => _lastLogLine; private set => SetProperty(ref _lastLogLine, value); }

    private string _openCodeStatus = string.Empty;
    public string OpenCodeStatus { get => _openCodeStatus; private set => SetProperty(ref _openCodeStatus, value); }

    private string _claudeCodeStatus = string.Empty;
    public string ClaudeCodeStatus { get => _claudeCodeStatus; private set => SetProperty(ref _claudeCodeStatus, value); }

    private string _kiloStatus = string.Empty;
    public string KiloStatus { get => _kiloStatus; private set => SetProperty(ref _kiloStatus, value); }

    public bool OpenCodeOn => OpenCodeReady && SyncOpenCode;
    public bool ClaudeCodeOn => ClaudeCodeReady && SyncClaudeCode;
    public bool KiloOn => KiloReady && SyncKilo;

    private void UpdateClientStatuses()
    {
        if (!UseOpenCode) OpenCodeStatus = "Not used: pick it in Setup";
        else if (string.IsNullOrWhiteSpace(OpenCodePath)) OpenCodeStatus = "Off: set opencode.json in Setup";
        else if (!SyncOpenCode) OpenCodeStatus = "Sync on load is off";
        else if (string.IsNullOrEmpty(OpenCodeStatus) || IsIdleClientStatus(OpenCodeStatus))
            OpenCodeStatus = "Syncs when a model loads";

        if (!UseClaudeCode) ClaudeCodeStatus = "Not used: pick it in Setup";
        else if (string.IsNullOrWhiteSpace(ClaudeCodePath)) ClaudeCodeStatus = "Off: set settings.json in Setup";
        else if (!SyncClaudeCode) ClaudeCodeStatus = "Sync on load is off";
        else if (string.IsNullOrEmpty(ClaudeCodeStatus) || IsIdleClientStatus(ClaudeCodeStatus))
            ClaudeCodeStatus = "Points at the model when it loads";

        if (!UseKilo) KiloStatus = "Not used: pick it in Setup";
        else if (string.IsNullOrWhiteSpace(KiloPath)) KiloStatus = "Off: set the Kilo config in Setup";
        else if (!SyncKilo) KiloStatus = "Sync on load is off";
        else if (string.IsNullOrEmpty(KiloStatus) || IsIdleClientStatus(KiloStatus))
            KiloStatus = "Syncs when a model loads";

        OnPropertyChanged(nameof(OpenCodeOn));
        OnPropertyChanged(nameof(ClaudeCodeOn));
        OnPropertyChanged(nameof(KiloOn));
    }

    /// <summary>A status written by <see cref="UpdateClientStatuses"/> itself rather than by a sync.</summary>
    private static bool IsIdleClientStatus(string status)
        => status.StartsWith("Off", StringComparison.Ordinal)
           || status.StartsWith("Sync on load", StringComparison.Ordinal)
           || status.StartsWith("Not used", StringComparison.Ordinal);

    // ---- Load / Stop button -------------------------------------------------------------

    /// <summary>True when the server is running the selected profile (the button then stops it).</summary>
    public bool IsSelectedRunning
        => _runningProfile is not null && string.Equals(_runningProfile, _selectedModel?.ProfileName, StringComparison.Ordinal);

    private string _startButtonText = "Load";
    public string StartButtonText { get => _startButtonText; private set => SetProperty(ref _startButtonText, value); }

    private string _startButtonDetail = "Ready";
    public string StartButtonDetail { get => _startButtonDetail; private set => SetProperty(ref _startButtonDetail, value); }

    private void UpdateStartButton()
    {
        if (IsSelectedRunning)
        {
            StartButtonText = "Stop";
            StartButtonDetail = Telemetry.ButtonDetail;
        }
        else if (_runningProfile is not null)
        {
            StartButtonText = "Switch";
            StartButtonDetail = Editor is { IsDirty: true } ? "Saves first" : "Load selected";
        }
        else
        {
            StartButtonText = "Load";
            StartButtonDetail = Editor is null ? "Pick a model"
                : !Editor.IsConfigured || Editor.IsDirty ? "Saves first"
                : "Ready";
        }
        OnPropertyChanged(nameof(IsSelectedRunning));
        StartStopCommand.RaiseCanExecuteChanged();
    }

    private void OnTelemetryPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(TelemetryViewModel.ButtonDetail) or nameof(TelemetryViewModel.IsServerRunning))
            UpdateStartButton();
    }

    private void OnRunningProfileChanged()
    {
        foreach (var item in Models)
            item.IsRunning = _runningProfile is not null && item.ProfileName == _runningProfile;
        UpdateStartButton();
    }

    // ---- Requests finished / memory measured -----------------------------------------------

    private void OnRequestFinished(string profile, double genTps, int outputTokens)
    {
        if (_history is null || !RememberBestTps || outputTokens < 32 || genTps <= 0) return;
        var stats = _history.GetOrAdd(profile);
        stats.LastGenTps = genTps;
        if (genTps > stats.BestGenTps) stats.BestGenTps = genTps;
        stats.UpdatedUtc = DateTime.UtcNow;
        _history.Save();
    }

    private void OnPeakVramMeasured(ModelConfig cfg, double usedGb)
    {
        if (_history is null) return;
        var stats = _history.GetOrAdd(cfg.ProfileName);
        var signature = RunHistoryService.SignatureFor(cfg);
        if (stats.VramSignature != signature)
        {
            stats.VramSignature = signature;
            stats.PeakVramGb = usedGb;
        }
        else
        {
            stats.PeakVramGb = Math.Max(stats.PeakVramGb, usedGb);
        }
        stats.UpdatedUtc = DateTime.UtcNow;
        _history.Save();
        RefreshGarage();
    }

    // ---- Garage -----------------------------------------------------------------------

    public ObservableCollection<ModelListItem> GarageModels { get; } = new();

    private int _garageFilterIndex;
    /// <summary>0 = all, 1 = fits the card, 2 = needs setup.</summary>
    public int GarageFilterIndex
    {
        get => _garageFilterIndex;
        set
        {
            if (value < 0) return;
            if (SetProperty(ref _garageFilterIndex, value)) ApplyGarageFilter();
        }
    }

    private string _garageSearch = string.Empty;
    public string GarageSearch
    {
        get => _garageSearch;
        set
        {
            if (SetProperty(ref _garageSearch, value ?? string.Empty)) ApplyGarageFilter();
        }
    }

    private string _garageAllLabel = "All";
    public string GarageAllLabel { get => _garageAllLabel; private set => SetProperty(ref _garageAllLabel, value); }

    private string _garageFitsLabel = "Fits the card";
    public string GarageFitsLabel { get => _garageFitsLabel; private set => SetProperty(ref _garageFitsLabel, value); }

    private string _garageSetupLabel = "Needs setup";
    public string GarageSetupLabel { get => _garageSetupLabel; private set => SetProperty(ref _garageSetupLabel, value); }

    /// <summary>The Garage list's selection. Mirrors <see cref="SelectedModel"/>, ignoring the null a filter change sends.</summary>
    public ModelListItem? GarageSelection
    {
        get => SelectedModel;
        set
        {
            if (value is not null && !ReferenceEquals(value, SelectedModel)) SelectedModel = value;
        }
    }

    private void RefreshGarage()
    {
        foreach (var item in Models)
        {
            if (_config.Models.TryGetValue(item.ProfileName, out var cfg))
                FillDetails(item, cfg);
            item.IsRunning = _runningProfile is not null && item.ProfileName == _runningProfile;
        }

        GarageAllLabel = $"All {Models.Count}";
        GarageFitsLabel = $"Fits the card {Models.Count(m => m.Fits || m.IsTight)}";
        GarageSetupLabel = $"Needs setup {Models.Count(m => m.NeedsSetup)}";
        ApplyGarageFilter();
        LoadGgufInfoInBackground();
    }

    private void ApplyGarageFilter()
    {
        var search = _garageSearch.Trim();
        var wanted = Models.Where(m =>
                (_garageFilterIndex != 1 || m.Fits || m.IsTight) &&
                (_garageFilterIndex != 2 || m.NeedsSetup) &&
                (search.Length == 0
                 || m.ProfileName.Contains(search, StringComparison.OrdinalIgnoreCase)
                 || m.FileName.Contains(search, StringComparison.OrdinalIgnoreCase)
                 || m.Quant.Contains(search, StringComparison.OrdinalIgnoreCase)
                 || m.Family.Contains(search, StringComparison.OrdinalIgnoreCase)))
            .ToList();

        if (!GarageModels.SequenceEqual(wanted))
        {
            GarageModels.Clear();
            foreach (var m in wanted) GarageModels.Add(m);
        }
        OnPropertyChanged(nameof(GarageSelection));
    }

    private string ModelPath(string fileName) => Path.Combine(_config.ModelsFolder, fileName);

    private int LayerCountFor(string fileName)
    {
        var path = ModelPath(fileName);
        return GgufInfoReader.IsCached(path) ? GgufInfoReader.Get(path)?.BlockCount ?? 0 : 0;
    }

    private GgufInfo? CachedInfo(string fileName)
    {
        var path = ModelPath(fileName);
        return GgufInfoReader.IsCached(path) ? GgufInfoReader.Get(path) : null;
    }

    private static long FileBytes(string path)
    {
        try
        {
            var f = new FileInfo(path);
            return f.Exists ? f.Length : 0;
        }
        catch (Exception)
        {
            return 0;
        }
    }

    /// <summary>"10 on CPU" when expert layers are kept in system RAM, by --n-cpu-moe or -ot.</summary>
    private static string CpuExpertChip(ModelConfig cfg, GgufInfo? info)
    {
        if (info is null || !info.IsMoe)
            return cfg.NCpuMoe > 0 ? $"{cfg.NCpuMoe} on CPU" : string.Empty;

        var placement = TensorPlacement.For(cfg);
        if (!placement.HasRules) return string.Empty;

        var count = 0;
        for (var l = 0; l < info.BlockCount; l++)
            if (placement.ExpertsOnCpu(l)) count++;
        return count > 0 ? $"{count} on CPU" : string.Empty;
    }

    /// <summary>The fit numbers for a profile on the GPUs it uses.</summary>
    private readonly record struct FitInput(VramEstimate Estimate, double TotalGb, bool Measured, GpuPlan Plan, double CapacityGb, int RigCount);

    private FitInput EstimateFor(ModelConfig cfg)
    {
        var info = CachedInfo(cfg.FileName);
        var rig = CurrentRig();
        var plan = GpuPlanner.Plan(rig, cfg);
        var estimate = VramEstimator.Estimate(cfg, info, FileBytes(ModelPath(cfg.FileName)), plan.ActiveCount);
        var capacity = plan.CapacityGb(estimate.OverheadPerGpuGb);

        if (_history?.Get(cfg.ProfileName) is { PeakVramGb: > 0 } stats
            && stats.VramSignature == RunHistoryService.SignatureFor(cfg))
            return new FitInput(estimate, stats.PeakVramGb, true, plan, capacity, rig.Count);

        return new FitInput(estimate, estimate.TotalGb, false, plan, capacity, rig.Count);
    }

    private void FillDetails(ModelListItem item, ModelConfig cfg)
    {
        var info = CachedInfo(cfg.FileName);
        item.Family = ModelNaming.Family(cfg.FileName) + (info?.IsMoe == true ? " MoE" : string.Empty);
        item.Quant = ModelNaming.Quant(cfg.FileName);
        item.ContextLabel = ModelNaming.ContextLabel(cfg.ContextSize);
        item.ExtraChip = CpuExpertChip(cfg, info);
        item.FileSizeGb = FileBytes(ModelPath(cfg.FileName)) / (1024d * 1024 * 1024);

        ApplyFit(EstimateFor(cfg),
            (w, c, cap, label, text, fits, tight, over, tip) =>
            {
                item.FitWeightsGb = w;
                item.FitCacheGb = c;
                item.CapacityGb = cap;
                item.FitLabel = label;
                item.FitText = text;
                item.Fits = fits;
                item.IsTight = tight;
                item.IsOver = over;
                item.FitTooltip = tip;
            });
    }

    private delegate void FitSink(double weights, double cache, double capacity, string label, string text,
                                  bool fits, bool tight, bool over, string tooltip);

    private static void ApplyFit(FitInput fit, FitSink sink)
    {
        var (estimate, total, measured, plan, capacity, rigCount) = fit;

        // Split the (possibly measured) total in the estimate's proportions for the bar.
        var estTotal = estimate.TotalGb;
        var cacheShare = estTotal > 0 ? estimate.KvGb / estTotal : 0;
        var cache = total * cacheShare;
        var weights = total - cache;

        var source = measured
            ? "Measured on your last run with these settings."
            : estimate.KvKnown
                ? "Estimated from the file size and the KV cache for this context. The real figure replaces it after the model runs."
                : "Estimated from the file size only (the model's header couldn't be read). The real figure replaces it after the model runs.";
        if (rigCount > 1) source += " " + plan.Describe();

        if (capacity <= 0)
        {
            // No card to measure against: scale the bar to the estimate itself.
            sink(weights, cache, Math.Max(1, Math.Ceiling(total * 1.1)), "Estimate", $"about {total:0.0} GB", true, false, false,
                 source + " Card size unknown: add your graphics cards in Setup.");
            return;
        }

        var over = total > capacity;
        var tight = !over && total > capacity * 0.94;
        var label = over ? "Over" : tight ? "Tight" : measured ? "Fits" : "Fits (est.)";
        var gpus = plan.ActiveCount > 1 ? $" · {plan.ActiveCount} GPUs" : string.Empty;
        sink(weights, cache, capacity, label, $"{total:0.0} / {capacity:0} GB{gpus}", !over && !tight, tight, over, source);
    }

    private void LoadGgufInfoInBackground()
    {
        if (_ggufLoading) return;
        var paths = Models.Select(m => ModelPath(m.FileName)).Where(p => !GgufInfoReader.IsCached(p)).Distinct().ToList();
        if (paths.Count == 0) return;

        _ggufLoading = true;
        Task.Run(() =>
        {
            foreach (var p in paths) GgufInfoReader.Get(p);
        }).ContinueWith(_ => Dispatch(() =>
        {
            _ggufLoading = false;
            RefreshGarage();
            if (Editor is not null) Editor.LayerCount = LayerCountFor(Editor.FileName);
            OnEditorChanged();
        }), TaskScheduler.Default);
    }

    // ---- Editor-derived state (Quick tune, tune sheet) ---------------------------------------

    private double _editorFitWeights;
    public double EditorFitWeights { get => _editorFitWeights; private set => SetProperty(ref _editorFitWeights, value); }

    private double _editorFitCache;
    public double EditorFitCache { get => _editorFitCache; private set => SetProperty(ref _editorFitCache, value); }

    private double _editorFitCapacity = 16;
    public double EditorFitCapacity { get => _editorFitCapacity; private set => SetProperty(ref _editorFitCapacity, value); }

    private string _editorFitText = string.Empty;
    public string EditorFitText { get => _editorFitText; private set => SetProperty(ref _editorFitText, value); }

    private string _editorFitDetail = string.Empty;
    public string EditorFitDetail { get => _editorFitDetail; private set => SetProperty(ref _editorFitDetail, value); }

    private bool _editorFitOver;
    public bool EditorFitOver { get => _editorFitOver; private set => SetProperty(ref _editorFitOver, value); }

    private bool _editorFitTight;
    public bool EditorFitTight { get => _editorFitTight; private set => SetProperty(ref _editorFitTight, value); }

    private string _commandPreview = string.Empty;
    public string CommandPreview { get => _commandPreview; private set => SetProperty(ref _commandPreview, value); }

    private void OnEditorChanged()
    {
        OnPropertyChanged(nameof(GarageSelection));
        UpdateStartButton();
        OpenTuneSheetCommand?.RaiseCanExecuteChanged();

        if (Editor is null)
        {
            Telemetry.SetStoppedModel("No model selected", "Pick one in the Garage", 0);
            EditorFitText = string.Empty;
            EditorFitDetail = string.Empty;
            CommandPreview = string.Empty;
            SyncEditorGpuOptions();
            if (IsTuneSheetOpen) IsTuneSheetOpen = false;
            return;
        }

        var cfg = Editor.ToModel();
        var quant = ModelNaming.Quant(cfg.FileName);
        var sizeGb = FileBytes(ModelPath(cfg.FileName)) / (1024d * 1024 * 1024);
        var detail = string.Join(", ", new[]
        {
            quant,
            sizeGb > 0 ? sizeGb.ToString("0.0", CultureInfo.InvariantCulture) + " GB file" : "file missing",
            Editor.IsConfigured ? "not loaded" : "not set up yet"
        }.Where(s => !string.IsNullOrEmpty(s)));
        Telemetry.SetStoppedModel(Editor.ProfileName, detail, cfg.ContextSize);

        var fit = EstimateFor(cfg);
        var measured = fit.Measured;
        var moreGpus = fit.RigCount > fit.Plan.ActiveCount;
        ApplyFit(fit,
            (w, c, cap, label, text, fits, tight, over, tip) =>
            {
                EditorFitWeights = w;
                EditorFitCache = c;
                EditorFitCapacity = cap;
                EditorFitOver = over;
                EditorFitTight = tight;
                EditorFitText = (measured ? "Measured " : "Estimated ") + text.Replace("about ", string.Empty);
                EditorFitDetail = over
                    ? fit.Plan.ActiveCount > 1
                        ? "Over the GPUs in use. Lower the context, use a smaller KV cache type, move layers to the CPU"
                          + (moreGpus ? ", or tick more GPUs." : ".")
                        : moreGpus
                            ? "Over this card. Use more GPUs (GPUs section), lower the context, use a smaller KV cache type, or move layers to the CPU."
                            : "Over the card. Lower the context, use a smaller KV cache type, or move layers to the CPU."
                    : tight
                        ? "Close to the limit. Other programs using the GPU could push it over."
                        : measured ? "Fits, based on the last run." : "Should fit.";
            });

        SyncEditorGpuOptions();
        if (IsTuneSheetOpen) UpdateCommandPreview();
    }

    private void UpdateCommandPreview()
    {
        if (Editor is null)
        {
            CommandPreview = string.Empty;
            return;
        }

        if (!string.Equals(_capsForPath, ServerPath, StringComparison.Ordinal))
        {
            if (ServerCapabilities.TryGetCached(ServerPath, out var caps))
            {
                _capsForPath = ServerPath;
                _caps = caps;
            }
            else
            {
                // Don't run llama-server --help on the UI thread: probe in the background and
                // redraw the preview when it's back (until then it shows the last known flag forms).
                var probing = ServerPath;
                ServerCapabilities.DetectAsync(probing).ContinueWith(_ => Dispatch(() =>
                {
                    if (IsTuneSheetOpen && string.Equals(probing, ServerPath, StringComparison.Ordinal))
                        UpdateCommandPreview();
                }), TaskScheduler.Default);
            }
        }

        var exe = string.IsNullOrWhiteSpace(ServerPath) ? "llama-server" : Path.GetFileName(ServerPath);
        var cfg = Editor.ToModel();
        CommandPreview = LlamaServerLauncher.EnvironmentPrefix(cfg) + exe + " "
                         + _launcher.BuildArguments(cfg, _config.ModelsFolder, _caps,
                             string.IsNullOrWhiteSpace(ServerPath) ? null : Path.GetDirectoryName(ServerPath));
    }
}
