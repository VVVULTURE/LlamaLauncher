using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.Threading;
using Avalonia.Threading;
using LlamaLauncher.Models;
using LlamaLauncher.Mvvm;
using LlamaLauncher.Services;

namespace LlamaLauncher.ViewModels;

/// <summary>What the server is doing, as the cluster shows it.</summary>
public enum ServerPhase
{
    Stopped,
    Loading,
    Idle,
    ReadingPrompt,
    Generating
}

/// <summary>
/// Drives the live gauge cluster. Generation and prompt speed come from polling
/// llama-server's /slots endpoint (token counts while a request runs); the official
/// end-of-request figures and draft acceptance come from the server's log lines; GPU
/// load, memory, temperature and power come from nvidia-smi.
/// </summary>
public sealed class TelemetryViewModel : ObservableObject, IDisposable
{
    private const int SparkSeconds = 60;
    private static readonly CultureInfo Ci = CultureInfo.InvariantCulture;

    private readonly SlotsPoller _poller = new();
    private readonly GpuMonitor _gpu = new();
    private readonly DispatcherTimer _pollTimer;
    private readonly DispatcherTimer _clockTimer;
    // Monotonic time base for poll deltas and prompt durations only (always differences of
    // two readings), so it doesn't need resetting per run; wall-clock text uses _startedUtc.
    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private CancellationTokenSource _cancel = new();

    private ModelConfig? _cfg;
    private DateTime _startedUtc;
    private DateTime? _lastRequestEndUtc;
    private bool _polling;
    private bool _everReachable;
    private SlotsStatus _lastStatus = SlotsStatus.Unreachable;

    private readonly Dictionary<int, (int Task, int Prompt, int Gen)> _prevSlots = new();
    private double _lastPollSeconds = double.NaN;
    private double _smoothing = 2.0;
    private double _genSmoothed;
    private double _promptSmoothed;

    // Current request (from /slots).
    private int _reqTask = -1;
    private int _reqPromptTokens;
    private int _reqGenerated;
    private double _reqPromptStart = double.NaN;
    private double _reqPromptSeconds;
    private int _contextUsed;
    private int _contextSize;

    // Last finished request (from llama-server's log).
    private double _lastGenTps = double.NaN;
    private double _lastPromptTps = double.NaN;
    private int _lastPromptTokens;
    private double _lastPromptMs;
    private double _lastDraft = double.NaN;

    // Latest reading per GPU (nvidia-smi number), and the GPUs the running profile uses
    // (null = all of them). The gauges show the used GPUs combined.
    private readonly SortedDictionary<int, GpuSample> _gpuSamples = new();
    // When each GPU last reported (monotonic seconds), so a card that disappears is dropped.
    private readonly Dictionary<int, double> _gpuSeen = new();
    private const double GpuStaleSeconds = 10;

    // When /slots stopped answering after having answered (NaN = it is answering).
    private double _unreachableSince = double.NaN;
    private const double UnreachableIdleSeconds = 5;
    private IReadOnlyCollection<int>? _monitored;
    private double _vramBaselineGb = double.NaN;
    private double _vramPeakGb;

    private readonly Queue<double> _spark = new();

    public TelemetryViewModel()
    {
        _pollTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(500) };
        _pollTimer.Tick += OnPollTick;

        _clockTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        _clockTimer.Tick += (_, _) => OnClockTick();

        _gpu.SampleReceived += sample => Dispatcher.UIThread.Post(() => OnGpuSample(sample));
        _gpu.Unavailable += _ => Dispatcher.UIThread.Post(OnGpuUnavailable);

        Refresh();
    }

    // ---- Hooks for MainViewModel --------------------------------------------

    /// <summary>Best generation speed seen for a profile (NaN = none).</summary>
    public Func<string, double>? BestFor { get; set; }

    /// <summary>Called when a request finishes: profile, generation tok/s, output tokens.</summary>
    public Action<string, double, int>? RequestFinished { get; set; }

    /// <summary>Called with the most GPU memory the running profile has used, net of what was in use before it loaded.</summary>
    public Action<ModelConfig, double>? PeakVramMeasured { get; set; }

    /// <summary>Raised when nvidia-smi reports a GPU appearing, disappearing or changing size (the Garage fit bars scale to them).</summary>
    public event Action? GpuTotalChanged;

    /// <summary>Applies the Setup options. Safe to call at any time.</summary>
    public void Configure(int refreshMs, double smoothingSeconds)
    {
        refreshMs = Math.Clamp(refreshMs, 200, 5000);
        _pollTimer.Interval = TimeSpan.FromMilliseconds(refreshMs);
        _smoothing = Math.Max(0, smoothingSeconds);
        RefreshText = refreshMs < 1000
            ? (refreshMs / 1000.0).ToString("0.##", Ci) + " s"
            : (refreshMs / 1000.0).ToString("0.#", Ci) + " s";
        _gpu.Start(Math.Max(500, refreshMs));
        Refresh();
    }

    /// <param name="gpus">nvidia-smi numbers of the GPUs the profile runs on; null or empty = all.</param>
    public void OnServerStarted(ModelConfig cfg, IReadOnlyCollection<int>? gpus = null)
    {
        ResetCancellation();

        _cfg = cfg;
        _monitored = gpus is { Count: > 0 } ? gpus : null;
        _startedUtc = DateTime.UtcNow;
        _lastRequestEndUtc = null;
        _everReachable = false;
        _lastStatus = SlotsStatus.Unreachable;
        _prevSlots.Clear();
        _lastPollSeconds = double.NaN;
        _unreachableSince = double.NaN;
        _genSmoothed = 0;
        _promptSmoothed = 0;
        _reqTask = -1;
        _reqPromptTokens = 0;
        _reqGenerated = 0;
        _reqPromptStart = double.NaN;
        _reqPromptSeconds = 0;
        _contextUsed = 0;
        _contextSize = cfg.ContextSize;
        _lastGenTps = double.NaN;
        _lastPromptTps = double.NaN;
        _lastPromptTokens = 0;
        _lastPromptMs = 0;
        _lastDraft = double.NaN;
        _vramBaselineGb = Combined()?.MemoryUsedGb ?? double.NaN;
        _vramPeakGb = 0;
        _spark.Clear();
        Phase = ServerPhase.Loading;

        _pollTimer.Start();
        _clockTimer.Start();
        Refresh();
    }

    public void OnServerStopped()
    {
        ReportPeakVram();
        _cancel.Cancel();
        _pollTimer.Stop();
        _clockTimer.Stop();
        _cfg = null;
        _monitored = null;
        _prevSlots.Clear();
        _spark.Clear();
        _contextUsed = 0;
        Phase = ServerPhase.Stopped;
        Refresh();
    }

    /// <summary>What to show in the middle of the dial while the server is stopped.</summary>
    public void SetStoppedModel(string title, string detail, int contextSize)
    {
        _stoppedTitle = title;
        _stoppedDetail = detail;
        if (_cfg is null) _contextSize = contextSize;
        Refresh();
    }

    private string _stoppedTitle = "No model selected";
    private string _stoppedDetail = string.Empty;

    /// <summary>Feeds one line of llama-server output; picks out the end-of-request timings.</summary>
    public void OnLogLine(string line)
    {
        if (_cfg is null) return;
        switch (ServerTimingParser.Parse(line))
        {
            case PromptTiming p:
                _lastPromptTps = p.TokensPerSecond;
                _lastPromptTokens = p.Tokens;
                _lastPromptMs = p.Milliseconds;
                break;
            case GenerationTiming g:
                if (g.Tokens > 0) _lastGenTps = g.TokensPerSecond;
                _lastRequestEndUtc = DateTime.UtcNow;
                RequestFinished?.Invoke(_cfg.ProfileName, g.TokensPerSecond, g.Tokens);
                ReportPeakVram();
                // Without /slots the log is the only signal; the request is over.
                if (_lastStatus != SlotsStatus.Ok) Phase = ServerPhase.Idle;
                break;
            case DraftTiming d:
                _lastDraft = d.Rate;
                break;
            default:
                return;
        }
        Refresh();
    }

    // ---- Polling --------------------------------------------------------------

    /// <summary>
    /// Timer entry point. It is async void by necessity (an event handler), so nothing may
    /// escape it: an exception here would be unobserved and take the process down.
    /// </summary>
    private async void OnPollTick(object? sender, EventArgs e)
    {
        try
        {
            await PollAsync();
        }
        catch (OperationCanceledException)
        {
            // Server stopped or restarted mid-poll.
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"Telemetry poll failed: {ex}");
        }
    }

    /// <summary>Cancels in-flight polls and starts a fresh token, disposing the old source.</summary>
    private void ResetCancellation()
    {
        var old = _cancel;
        _cancel = new CancellationTokenSource();
        old.Cancel();
        old.Dispose();
    }

    private async System.Threading.Tasks.Task PollAsync()
    {
        if (_polling || _cfg is null) return;
        _polling = true;
        try
        {
            var cfg = _cfg;
            var (status, slots) = await _poller.PollAsync(cfg.Host, cfg.Port, _cancel.Token);
            if (!ReferenceEquals(cfg, _cfg)) return; // server changed while waiting
            Apply(status, slots);
        }
        finally
        {
            _polling = false;
        }
    }

    private void Apply(SlotsStatus status, IReadOnlyList<SlotState> slots)
    {
        _lastStatus = status;
        var now = _clock.Elapsed.TotalSeconds;

        if (status != SlotsStatus.Ok)
        {
            if (!_everReachable)
                Phase = ServerPhase.Loading;
            else if (status == SlotsStatus.Unsupported && Phase is ServerPhase.ReadingPrompt or ServerPhase.Generating)
                Phase = ServerPhase.Idle;
            else if (status == SlotsStatus.Unreachable && Phase is ServerPhase.ReadingPrompt or ServerPhase.Generating)
            {
                // One missed poll is normal under load; a server that stays silent is no longer
                // known to be generating, so don't leave a frozen gauge reading "Generating".
                if (double.IsNaN(_unreachableSince)) _unreachableSince = now;
                else if (now - _unreachableSince >= UnreachableIdleSeconds)
                {
                    Phase = ServerPhase.Idle;
                    _genSmoothed = 0;
                    _promptSmoothed = 0;
                }
            }

            if (status == SlotsStatus.Unsupported) _everReachable = true;
            _lastPollSeconds = now;
            Refresh();
            return;
        }

        _everReachable = true;
        _unreachableSince = double.NaN;
        var dt = double.IsNaN(_lastPollSeconds) ? 0 : now - _lastPollSeconds;
        _lastPollSeconds = now;

        double genDelta = 0, promptDelta = 0;
        var processing = false;
        var generating = false;
        var contextUsed = 0;
        var contextSize = 0;
        SlotState? busy = null;

        foreach (var s in slots)
        {
            contextSize = Math.Max(contextSize, s.ContextSize);
            contextUsed = Math.Max(contextUsed, s.TokensInContext);

            if (_prevSlots.TryGetValue(s.Id, out var prev) && prev.Task == s.TaskId)
            {
                genDelta += Math.Max(0, s.TokensGenerated - prev.Gen);
                promptDelta += Math.Max(0, s.PromptTokensProcessed - prev.Prompt);
            }
            else if (s.IsProcessing)
            {
                genDelta += s.TokensGenerated;
                promptDelta += s.PromptTokensProcessed;
            }
            _prevSlots[s.Id] = (s.TaskId, s.PromptTokensProcessed, s.TokensGenerated);

            if (s.IsProcessing)
            {
                processing = true;
                busy ??= s;
                if (s.TokensGenerated > 0) generating = true;
            }
        }

        if (contextSize > 0) _contextSize = contextSize;
        _contextUsed = contextUsed;

        var alpha = _smoothing <= 0 || dt <= 0 ? 1 : 1 - Math.Exp(-dt / _smoothing);

        if (busy is not null)
        {
            if (busy.TaskId != _reqTask)
            {
                _reqTask = busy.TaskId;
                _reqPromptStart = now - dt;
                _reqPromptSeconds = 0;
                _genSmoothed = 0;
                _promptSmoothed = 0;
            }
            _reqPromptTokens = busy.PromptTokensProcessed;
            _reqGenerated = busy.TokensGenerated;
        }

        if (dt > 0)
        {
            if (generating)
            {
                var rate = genDelta / dt;
                _genSmoothed = _genSmoothed <= 0 ? rate : _genSmoothed + alpha * (rate - _genSmoothed);
            }
            else if (processing)
            {
                var rate = promptDelta / dt;
                _promptSmoothed = _promptSmoothed <= 0 ? rate : _promptSmoothed + alpha * (rate - _promptSmoothed);
                if (!double.IsNaN(_reqPromptStart)) _reqPromptSeconds = now - _reqPromptStart;
            }
        }

        Phase = !processing ? ServerPhase.Idle : generating ? ServerPhase.Generating : ServerPhase.ReadingPrompt;
        Refresh();
    }

    private void OnClockTick()
    {
        if (_cfg is null) return;
        _spark.Enqueue(Phase == ServerPhase.Generating ? _genSmoothed : 0);
        while (_spark.Count > SparkSeconds) _spark.Dequeue();
        Spark = _spark.ToArray();
        Refresh();
    }

    private void OnGpuSample(GpuSample sample)
    {
        var totalChanged = !_gpuSamples.TryGetValue(sample.Index, out var previous)
                           || Math.Abs(previous.MemoryTotalGb - sample.MemoryTotalGb) > 0.01;
        _gpuSamples[sample.Index] = sample;

        // A card that stopped reporting (removed, fell off the bus, driver reset) must not keep
        // counting in the totals, the detected-GPU list or the end-of-round check below.
        var nowSeconds = _clock.Elapsed.TotalSeconds;
        _gpuSeen[sample.Index] = nowSeconds;
        foreach (var stale in _gpuSeen.Where(kv => nowSeconds - kv.Value > GpuStaleSeconds).Select(kv => kv.Key).ToList())
        {
            _gpuSeen.Remove(stale);
            if (_gpuSamples.Remove(stale)) totalChanged = true;
        }

        GpuAvailable = true;
        GpuName = _gpuSamples.Values.First().Name;

        // nvidia-smi prints one line per GPU each interval; act once the last GPU's line is in,
        // so combined figures are never half old, half new.
        var endOfRound = sample.Index == _gpuSamples.Keys.Max();
        if (endOfRound && Combined() is { } combined)
        {
            if (_cfg is not null && Phase == ServerPhase.Loading)
            {
                // While a switch unloads the previous model, memory dips; the lowest reading is the baseline.
                _vramBaselineGb = double.IsNaN(_vramBaselineGb) ? combined.MemoryUsedGb : Math.Min(_vramBaselineGb, combined.MemoryUsedGb);
            }
            else if (_cfg is not null)
            {
                _vramPeakGb = Math.Max(_vramPeakGb, combined.MemoryUsedGb);
            }
        }
        if (totalChanged)
        {
            OnPropertyChanged(nameof(DetectedGpus));
            OnPropertyChanged(nameof(GpuCount));
            GpuTotalChanged?.Invoke();
        }
        if (endOfRound || totalChanged) Refresh();
    }

    /// <summary>The GPUs in use (or all) as one reading: memory and power added up, load averaged, hottest temperature.</summary>
    private GpuSample? Combined()
    {
        if (_gpuSamples.Count == 0) return null;
        var list = _monitored is null
            ? _gpuSamples.Values.ToList()
            : _gpuSamples.Values.Where(g => _monitored.Contains(g.Index)).ToList();
        if (list.Count == 0) list = _gpuSamples.Values.ToList();
        if (list.Count == 1) return list[0];

        static double Sum(IEnumerable<double> values)
        {
            var known = values.Where(v => !double.IsNaN(v)).ToList();
            return known.Count == 0 ? double.NaN : known.Sum();
        }

        var loads = list.Select(g => g.LoadPercent).Where(v => !double.IsNaN(v)).ToList();
        var temps = list.Select(g => g.TemperatureC).Where(v => !double.IsNaN(v)).ToList();
        return new GpuSample(
            -1,
            SummaryName(list.Select(g => g.Name).ToList()),
            loads.Count == 0 ? double.NaN : loads.Average(),
            Sum(list.Select(g => g.MemoryUsedGb)),
            Sum(list.Select(g => g.MemoryTotalGb)),
            temps.Count == 0 ? double.NaN : temps.Max(),
            Sum(list.Select(g => g.PowerW)),
            Sum(list.Select(g => g.PowerLimitW)));
    }

    /// <summary>"GPU 1  RTX 5060 Ti  48%  12.1 / 15.9 GB  61 °C  142 W".</summary>
    private string GpuLine(GpuSample d)
    {
        var load = double.IsNaN(d.LoadPercent) ? "–" : d.LoadPercent.ToString("0", Ci) + "%";
        var memory = d.MemoryUsedGb.ToString("0.0", Ci) + " / " + d.MemoryTotalGb.ToString("0.0", Ci) + " GB";
        var temp = double.IsNaN(d.TemperatureC) ? "–" : d.TemperatureC.ToString("0", Ci) + " °C";
        var power = double.IsNaN(d.PowerW) ? "–" : d.PowerW.ToString("0", Ci) + " W";
        var unused = _monitored is not null && !_monitored.Contains(d.Index) ? "  (not used by this model)" : string.Empty;
        return $"GPU {d.Index.ToString(Ci)}  {ShortName(d.Name)}  {load}  {memory}  {temp}  {power}{unused}";
    }

    private static string ShortName(string name)
        => name.Replace("NVIDIA ", string.Empty).Replace("GeForce ", string.Empty).Trim();

    /// <summary>"RTX 5060 Ti", "2 × RTX 5060 Ti", or "3 GPUs" for mixed cards.</summary>
    private static string SummaryName(IReadOnlyList<string> names)
    {
        if (names.Count == 0) return string.Empty;
        var shortNames = names.Select(ShortName).ToList();
        if (shortNames.Count == 1) return shortNames[0];
        return shortNames.Distinct(StringComparer.OrdinalIgnoreCase).Count() == 1
            ? $"{shortNames.Count} × {shortNames[0]}"
            : $"{shortNames.Count} GPUs";
    }

    private void OnGpuUnavailable()
    {
        var hadCard = _gpuSamples.Count > 0;
        _gpuSamples.Clear();
        _gpuSeen.Clear();
        GpuAvailable = false;
        OnPropertyChanged(nameof(DetectedGpus));
        OnPropertyChanged(nameof(GpuCount));
        if (hadCard) GpuTotalChanged?.Invoke(); // fit checks fall back to the card picked in Setup
        Refresh();
    }

    private void ReportPeakVram()
    {
        if (_cfg is null || _vramPeakGb <= 0 || double.IsNaN(_vramBaselineGb)) return;
        var used = _vramPeakGb - _vramBaselineGb;
        if (used > 0.2) PeakVramMeasured?.Invoke(_cfg, used);
    }

    // ---- Bound state -------------------------------------------------------

    private ServerPhase _phase = ServerPhase.Stopped;
    public ServerPhase Phase
    {
        get => _phase;
        private set
        {
            if (SetProperty(ref _phase, value))
            {
                OnPropertyChanged(nameof(IsServerRunning));
                OnPropertyChanged(nameof(IsLive));
                OnPropertyChanged(nameof(IsIdle));
                OnPropertyChanged(nameof(IsStopped));
                OnPropertyChanged(nameof(IsLoading));
                OnPropertyChanged(nameof(IsGenerating));
                OnPropertyChanged(nameof(IsReadingPrompt));
            }
        }
    }

    public bool IsGenerating => _phase == ServerPhase.Generating;
    public bool IsReadingPrompt => _phase == ServerPhase.ReadingPrompt;

    public bool IsServerRunning => _phase != ServerPhase.Stopped;
    public bool IsLive => _phase is ServerPhase.Generating or ServerPhase.ReadingPrompt;
    public bool IsIdle => _phase == ServerPhase.Idle;
    public bool IsStopped => _phase == ServerPhase.Stopped;
    public bool IsLoading => _phase == ServerPhase.Loading;

    private bool _gpuAvailable;
    public bool GpuAvailable { get => _gpuAvailable; private set => SetProperty(ref _gpuAvailable, value); }

    private string _gpuName = string.Empty;
    public string GpuName { get => _gpuName; private set => SetProperty(ref _gpuName, value); }

    /// <summary>Memory on all GPUs together in GB, or 0 when nvidia-smi isn't available.</summary>
    public double GpuTotalGb => _gpuSamples.Values.Sum(g => g.MemoryTotalGb);

    /// <summary>Number of GPUs nvidia-smi reports (0 without an NVIDIA driver).</summary>
    public int GpuCount => _gpuSamples.Count;

    /// <summary>Every GPU nvidia-smi reports, by number, with its short name and memory.</summary>
    public IReadOnlyList<RigGpu> DetectedGpus
        => _gpuSamples.Values.Select(g => new RigGpu(g.Index, ShortName(g.Name), g.MemoryTotalGb)).ToList();

    /// <summary>"RTX 5060 Ti, 16 GB", "2 × RTX 5060 Ti, 32 GB" or "3 GPUs, 56 GB".</summary>
    public string GpuSummary => _gpuSamples.Count > 0
        ? $"{SummaryName(_gpuSamples.Values.Select(g => g.Name).ToList())}, {GpuTotalGb:0} GB"
        : "Not found (needs an NVIDIA card and driver)";

    private string _gpuDetail = string.Empty;
    /// <summary>One line per GPU (number, name, load, memory, temperature, power), for tooltips.</summary>
    public string GpuDetail { get => _gpuDetail; private set => SetProperty(ref _gpuDetail, value); }

    private string _refreshText = "0.5 s";
    public string RefreshText { get => _refreshText; private set => SetProperty(ref _refreshText, value); }

    private IReadOnlyList<double> _sparkValues = Array.Empty<double>();
    public IReadOnlyList<double> Spark { get => _sparkValues; private set => SetProperty(ref _sparkValues, value); }

    // Status chip
    private string _statusText = string.Empty;
    public string StatusText { get => _statusText; private set => SetProperty(ref _statusText, value); }

    // Main dial
    private double _genValue = double.NaN;
    public double GenValue { get => _genValue; private set => SetProperty(ref _genValue, value); }
    private double _genGhost = double.NaN;
    public double GenGhost { get => _genGhost; private set => SetProperty(ref _genGhost, value); }
    private double _genMax = 80;
    public double GenMax
    {
        get => _genMax;
        private set
        {
            if (SetProperty(ref _genMax, value))
            {
                OnPropertyChanged(nameof(GenLabelStep));
                OnPropertyChanged(nameof(GenMinorStep));
            }
        }
    }
    public double GenLabelStep => _genMax / 4;
    public double GenMinorStep => _genMax / 16;
    private string _genText = "–";
    public string GenText { get => _genText; private set => SetProperty(ref _genText, value); }
    private string _genUnit = "tok/s generating";
    public string GenUnit { get => _genUnit; private set => SetProperty(ref _genUnit, value); }
    private double _best = double.NaN;
    public double Best { get => _best; private set => SetProperty(ref _best, value); }

    private string _modelTitle = string.Empty;
    public string ModelTitle { get => _modelTitle; private set => SetProperty(ref _modelTitle, value); }
    private string _modelDetail = string.Empty;
    public string ModelDetail { get => _modelDetail; private set => SetProperty(ref _modelDetail, value); }

    // Prompt dial
    private double _promptValue = double.NaN;
    public double PromptValue { get => _promptValue; private set => SetProperty(ref _promptValue, value); }
    private double _promptGhost = double.NaN;
    public double PromptGhost { get => _promptGhost; private set => SetProperty(ref _promptGhost, value); }
    private double _promptMax = 1000;
    public double PromptMax
    {
        get => _promptMax;
        private set
        {
            if (SetProperty(ref _promptMax, value))
            {
                OnPropertyChanged(nameof(PromptLabelStep));
                OnPropertyChanged(nameof(PromptMinorStep));
            }
        }
    }
    public double PromptLabelStep => _promptMax / 2;
    public double PromptMinorStep => _promptMax / 10;
    private string _promptText = "–";
    public string PromptText { get => _promptText; private set => SetProperty(ref _promptText, value); }
    private string _promptDetail = "No requests yet";
    public string PromptDetail { get => _promptDetail; private set => SetProperty(ref _promptDetail, value); }

    // GPU dial
    private double _gpuLoad = double.NaN;
    public double GpuLoad { get => _gpuLoad; private set => SetProperty(ref _gpuLoad, value); }
    private string _gpuLoadText = "–";
    public string GpuLoadText { get => _gpuLoadText; private set => SetProperty(ref _gpuLoadText, value); }
    private string _vramText = "GPU not available";
    public string VramText { get => _vramText; private set => SetProperty(ref _vramText, value); }

    // Small gauges
    private string _draftText = "–";
    public string DraftText
    {
        get => _draftText;
        private set
        {
            if (SetProperty(ref _draftText, value)) OnPropertyChanged(nameof(HasDraft));
        }
    }
    public bool HasDraft => _draftText != "–";
    private int _draftLit;
    public int DraftLit { get => _draftLit; private set => SetProperty(ref _draftLit, value); }

    private string _contextText = "0";
    public string ContextText { get => _contextText; private set => SetProperty(ref _contextText, value); }
    private string _contextOfText = string.Empty;
    public string ContextOfText { get => _contextOfText; private set => SetProperty(ref _contextOfText, value); }
    private int _contextLit;
    public int ContextLit { get => _contextLit; private set => SetProperty(ref _contextLit, value); }

    private string _tempText = "–";
    public string TempText { get => _tempText; private set => SetProperty(ref _tempText, value); }
    private int _tempLit;
    public int TempLit { get => _tempLit; private set => SetProperty(ref _tempLit, value); }

    private string _powerText = "–";
    public string PowerText { get => _powerText; private set => SetProperty(ref _powerText, value); }
    private int _powerLit;
    public int PowerLit { get => _powerLit; private set => SetProperty(ref _powerLit, value); }

    // Load / Stop button
    private string _buttonDetail = "Ready";
    public string ButtonDetail { get => _buttonDetail; private set => SetProperty(ref _buttonDetail, value); }

    // ---- Presentation -----------------------------------------------------------

    private void Refresh()
    {
        var phase = _phase;
        var running = _cfg is not null;

        // Status chip
        StatusText = phase switch
        {
            ServerPhase.Stopped => "Server stopped",
            ServerPhase.Loading => "Loading model",
            ServerPhase.Idle when _lastStatus == SlotsStatus.Unsupported => "Idle; live speed needs llama-server's /slots",
            ServerPhase.Idle when _lastStatus == SlotsStatus.Unreachable => "Running; can't reach /slots, showing log figures",
            ServerPhase.Idle => "Idle, server loaded and waiting",
            ServerPhase.ReadingPrompt => $"Live, reading the prompt, updating every {RefreshText}",
            _ => $"Live, updating every {RefreshText}"
        };

        // Best and scales
        Best = running && BestFor is not null ? BestFor(_cfg!.ProfileName) : double.NaN;
        var genPeak = Max(_genSmoothed, _lastGenTps, Best);
        GenMax = PickScale(genPeak, new[] { 40d, 80, 160, 320, 640 });
        var promptPeak = Max(_promptSmoothed, _lastPromptTps, ReqPromptRate());
        PromptMax = PickScale(promptPeak, new[] { 500d, 1000, 2000, 5000, 10000, 20000 });

        // Main dial
        if (phase == ServerPhase.Generating)
        {
            GenValue = _genSmoothed;
            GenGhost = double.NaN;
            GenText = _genSmoothed.ToString("0.0", Ci);
            GenUnit = "tok/s generating";
        }
        else if (running && phase != ServerPhase.Loading && !double.IsNaN(_lastGenTps))
        {
            GenValue = double.NaN;
            GenGhost = _lastGenTps;
            GenText = _lastGenTps.ToString("0.0", Ci);
            GenUnit = "tok/s, last request";
        }
        else
        {
            GenValue = double.NaN;
            GenGhost = double.NaN;
            GenText = "–";
            GenUnit = "tok/s generating";
        }

        // Model title
        if (!running)
        {
            ModelTitle = _stoppedTitle;
            ModelDetail = _stoppedDetail;
        }
        else
        {
            ModelTitle = _cfg!.ProfileName;
            ModelDetail = phase switch
            {
                ServerPhase.Loading => "Loading " + _cfg.FileName,
                ServerPhase.ReadingPrompt => $"Request {_reqTask}, reading {_reqPromptTokens:N0} prompt tokens",
                ServerPhase.Generating => $"Request {_reqTask}, {_reqGenerated:N0} tokens out",
                _ => _lastRequestEndUtc is { } end
                    ? $"Waiting for a request, last one {Ago(end)} ago"
                    : "Waiting for the first request"
            };
        }

        // Prompt dial
        if (phase == ServerPhase.ReadingPrompt)
        {
            PromptValue = _promptSmoothed;
            PromptGhost = double.NaN;
            PromptText = _promptSmoothed.ToString("0", Ci);
            PromptDetail = $"{_reqPromptTokens:N0} tokens read in {_reqPromptSeconds:0.0} s";
        }
        else if (phase == ServerPhase.Generating && ReqPromptRate() > 0)
        {
            PromptValue = double.NaN;
            PromptGhost = ReqPromptRate();
            PromptText = ReqPromptRate().ToString("0", Ci);
            PromptDetail = $"{_reqPromptTokens:N0} tokens read in {_reqPromptSeconds:0.0} s";
        }
        else if (running && !double.IsNaN(_lastPromptTps))
        {
            PromptValue = double.NaN;
            PromptGhost = _lastPromptTps;
            PromptText = _lastPromptTps.ToString("0", Ci);
            PromptDetail = $"Last request: {_lastPromptTokens:N0} tokens in {_lastPromptMs / 1000:0.0} s";
        }
        else
        {
            PromptValue = double.NaN;
            PromptGhost = double.NaN;
            PromptText = "–";
            PromptDetail = running ? "Waiting for the first request" : "No requests yet";
        }

        // GPU
        if (Combined() is { } g)
        {
            GpuLoad = double.IsNaN(g.LoadPercent) ? double.NaN : g.LoadPercent;
            GpuLoadText = double.IsNaN(g.LoadPercent) ? "–" : g.LoadPercent.ToString("0", Ci) + "%";
            var inUse = _monitored is null ? _gpuSamples.Count : _gpuSamples.Keys.Count(k => _monitored.Contains(k));
            VramText = inUse > 1
                ? $"{g.MemoryUsedGb:0.0} GB VRAM in use on {inUse} GPUs"
                : $"{g.MemoryUsedGb:0.0} GB VRAM in use";
            TempText = double.IsNaN(g.TemperatureC) ? "–" : g.TemperatureC.ToString("0", Ci);
            TempLit = double.IsNaN(g.TemperatureC) ? 0 : (int)Math.Clamp(Math.Round(g.TemperatureC / 10), 0, 10);
            PowerText = double.IsNaN(g.PowerW) ? "–" : g.PowerW.ToString("0", Ci);
            var limit = double.IsNaN(g.PowerLimitW) || g.PowerLimitW <= 0 ? 0 : g.PowerLimitW;
            PowerLit = double.IsNaN(g.PowerW) || limit <= 0 ? 0 : (int)Math.Clamp(Math.Round(10 * g.PowerW / limit), 0, 10);
        }
        else
        {
            GpuLoad = double.NaN;
            GpuLoadText = "–";
            VramText = "GPU not available";
            TempText = "–";
            TempLit = 0;
            PowerText = "–";
            PowerLit = 0;
        }
        GpuDetail = string.Join(Environment.NewLine, _gpuSamples.Values.Select(GpuLine));
        OnPropertyChanged(nameof(GpuSummary));
        OnPropertyChanged(nameof(GpuTotalGb));

        // Draft
        if (running && !double.IsNaN(_lastDraft))
        {
            DraftText = (_lastDraft * 100).ToString("0", Ci);
            DraftLit = (int)Math.Clamp(Math.Round(_lastDraft * 10), 0, 10);
        }
        else
        {
            DraftText = "–";
            DraftLit = 0;
        }

        // Context
        ContextText = FormatTokens(running ? _contextUsed : 0);
        ContextOfText = _contextSize > 0 ? " of " + ModelNaming.ContextLabel(_contextSize) : string.Empty;
        ContextLit = _contextSize > 0 && running
            ? (int)Math.Clamp(Math.Ceiling(10.0 * _contextUsed / _contextSize - 0.001), 0, 10)
            : 0;

        // Button
        ButtonDetail = phase switch
        {
            ServerPhase.Stopped => "Ready",
            ServerPhase.Loading => "Loading",
            ServerPhase.Idle when _lastRequestEndUtc is { } end => "Idle " + Ago(end),
            _ => "Running " + Ago(_startedUtc)
        };
    }

    private double ReqPromptRate()
        => _reqPromptSeconds > 0.05 ? _reqPromptTokens / _reqPromptSeconds : 0;

    private static double Max(params double[] values)
        => values.Where(v => !double.IsNaN(v)).DefaultIfEmpty(0).Max();

    private static double PickScale(double peak, double[] scales)
    {
        foreach (var s in scales)
            if (peak * 1.1 <= s) return s;
        return scales[^1];
    }

    private static string FormatTokens(int tokens)
        => tokens >= 1000 ? (tokens / 1000.0).ToString("0.0", Ci) + "K" : tokens.ToString(Ci);

    private static string Ago(DateTime utc)
    {
        var span = DateTime.UtcNow - utc;
        if (span.TotalSeconds < 60) return $"{Math.Max(0, (int)span.TotalSeconds)} s";
        if (span.TotalMinutes < 60) return $"{(int)span.TotalMinutes} min";
        return $"{(int)span.TotalHours} h {span.Minutes} min";
    }

    public void Dispose()
    {
        _pollTimer.Tick -= OnPollTick;
        _cancel.Cancel();
        _cancel.Dispose();
        _pollTimer.Stop();
        _clockTimer.Stop();
        _poller.Dispose();
        _gpu.Dispose();
    }
}
