using System;
using System.Collections.Generic;
using System.Globalization;
using System.Runtime.CompilerServices;
using LlamaLauncher.Models;
using LlamaLauncher.Mvvm;
using LlamaLauncher.Services;

namespace LlamaLauncher.ViewModels;

/// <summary>
/// Editable surface over a <see cref="ModelConfig"/>. Every field edit flips
/// <see cref="IsDirty"/> so the UI can enable Save/Cancel and gate Load.
/// </summary>
public sealed class ModelConfigViewModel : ObservableObject
{
    public ModelConfigViewModel(ModelConfig source)
    {
        FileName = source.FileName;
        LoadFrom(source);
        IsDirty = false; // LoadFrom set fields directly; start clean
    }

    public string FileName { get; }

    private bool _isDirty;
    public bool IsDirty
    {
        get => _isDirty;
        set => SetProperty(ref _isDirty, value);
    }

    private bool _isConfigured;
    public bool IsConfigured
    {
        get => _isConfigured;
        set => SetProperty(ref _isConfigured, value);
    }

    private string _profileName = string.Empty;
    public string ProfileName { get => _profileName; set => SetEdit(ref _profileName, value); }

    // ---- Backing fields ----------------------------------------------------
    private string _alias = string.Empty;
    private string _host = "0.0.0.0";
    private int _port = 8080;
    private int _gpuLayers = 99;
    private bool _flashAttention = true;
    private int _contextSize = 131072;

    private bool _speculativeEnabled = true;
    private string _specType = "draft-mtp";
    private int _specDraftNMax = 2;

    private string _cacheTypeK = "q4_0";
    private string _cacheTypeV = "q4_0";
    private bool _kvUnified = true;

    private int _parallel = 1;
    private int _batchSize = 512;
    private int _uBatchSize = 256;
    private int _threads = 12;
    private int _threadsBatch = 12;
    private int _threadsHttp = 8;

    private int _nCpuMoe;
    private string _gpuDevices = string.Empty;
    private string _splitMode = string.Empty;
    private string _tensorSplit = string.Empty;
    private int _mainGpu = -1;
    private int _cacheReuse;
    private string _chatTemplateKwargs = string.Empty;
    private string _chatTemplateFile = string.Empty;

    private bool _noMmap = true;
    private bool _mlock = true;
    private bool _jinja = true;
    private bool _perf = true;

    private double _temperature = 1.0;
    private double _topP = 0.95;
    private int _topK = 20;
    private double _minP;
    private double _presencePenalty;
    private bool _samplingEnabled = true;

    private string _extraArgs = string.Empty;

    // ---- Public properties (edits mark dirty) ------------------------------
    public string Alias { get => _alias; set => SetEdit(ref _alias, value); }
    public string Host { get => _host; set => SetEdit(ref _host, value); }
    /// <summary>1-65535; a typed value outside that range is clamped so llama-server never gets an impossible port.</summary>
    public int Port
    {
        get => _port;
        set
        {
            var clamped = Math.Clamp(value, 1, 65535);
            // Unchanged after clamping: still tell the view, so the box shows the clamped number.
            if (!SetEdit(ref _port, clamped) && clamped != value) OnPropertyChanged();
        }
    }
    public int GpuLayers { get => _gpuLayers; set => SetEdit(ref _gpuLayers, value); }
    public bool FlashAttention { get => _flashAttention; set => SetEdit(ref _flashAttention, value); }
    /// <summary>Tokens; 0 means the model's own trained context. Negative values become 0.</summary>
    public int ContextSize
    {
        get => _contextSize;
        set
        {
            var clamped = Math.Max(0, value);
            if (!SetEdit(ref _contextSize, clamped) && clamped != value) OnPropertyChanged();
        }
    }

    public bool SpeculativeEnabled { get => _speculativeEnabled; set => SetEdit(ref _speculativeEnabled, value); }
    public string SpecType { get => _specType; set => SetEdit(ref _specType, value); }
    public int SpecDraftNMax { get => _specDraftNMax; set => SetEdit(ref _specDraftNMax, value); }

    public string CacheTypeK { get => _cacheTypeK; set => SetEdit(ref _cacheTypeK, value); }
    public string CacheTypeV { get => _cacheTypeV; set => SetEdit(ref _cacheTypeV, value); }
    public bool KvUnified { get => _kvUnified; set => SetEdit(ref _kvUnified, value); }

    public int Parallel { get => _parallel; set => SetEdit(ref _parallel, value); }
    public int BatchSize { get => _batchSize; set => SetEdit(ref _batchSize, value); }
    public int UBatchSize { get => _uBatchSize; set => SetEdit(ref _uBatchSize, value); }
    public int Threads { get => _threads; set => SetEdit(ref _threads, value); }
    public int ThreadsBatch { get => _threadsBatch; set => SetEdit(ref _threadsBatch, value); }
    public int ThreadsHttp { get => _threadsHttp; set => SetEdit(ref _threadsHttp, value); }

    public int NCpuMoe { get => _nCpuMoe; set => SetEdit(ref _nCpuMoe, value); }
    public int CacheReuse { get => _cacheReuse; set => SetEdit(ref _cacheReuse, value); }
    public string ChatTemplateKwargs
    {
        get => _chatTemplateKwargs;
        set
        {
            // ThinkingIndex is derived from this field; raise it only on a real change.
            if (SetEdit(ref _chatTemplateKwargs, value)) OnPropertyChanged(nameof(ThinkingIndex));
        }
    }

    // --- Thinking-level convenience: a friendly picker that writes ChatTemplateKwargs. ---
    // Deliberately avoids "high"/"xhigh": those names differ per model family and an
    // invalid one makes some templates (e.g. Qwen3.8) 500 on every request. "Model
    // default" (empty) leaves the model at its own maximum instead.
    public string[] ThinkingLevels { get; } = { "Model default", "Off (no thinking)", "Low", "Medium" };

    private static readonly string[] ThinkingKwargs =
    {
        "",
        "{\"enable_thinking\": false}",
        "{\"reasoning_effort\": \"low\"}",
        "{\"reasoning_effort\": \"medium\"}"
    };

    /// <summary>
    /// Index into <see cref="ThinkingLevels"/> derived from ChatTemplateKwargs;
    /// -1 when the field holds a custom value. Setting it writes the preset JSON.
    /// </summary>
    public int ThinkingIndex
    {
        get
        {
            var cur = Normalize(_chatTemplateKwargs);
            for (var i = 0; i < ThinkingKwargs.Length; i++)
                if (Normalize(ThinkingKwargs[i]) == cur) return i;
            return -1;
        }
        set
        {
            if (value >= 0 && value < ThinkingKwargs.Length)
                ChatTemplateKwargs = ThinkingKwargs[value];
        }
    }

    private static string Normalize(string? s) => (s ?? string.Empty).Replace(" ", string.Empty);
    public string ChatTemplateFile { get => _chatTemplateFile; set => SetEdit(ref _chatTemplateFile, value); }

    public bool NoMmap { get => _noMmap; set => SetEdit(ref _noMmap, value); }
    public bool Mlock { get => _mlock; set => SetEdit(ref _mlock, value); }
    public bool Jinja { get => _jinja; set => SetEdit(ref _jinja, value); }
    public bool Perf { get => _perf; set => SetEdit(ref _perf, value); }

    public bool SamplingEnabled { get => _samplingEnabled; set => SetEdit(ref _samplingEnabled, value); }
    public double Temperature { get => _temperature; set => SetEdit(ref _temperature, value); }
    public double TopP { get => _topP; set => SetEdit(ref _topP, value); }
    public int TopK { get => _topK; set => SetEdit(ref _topK, value); }
    public double MinP { get => _minP; set => SetEdit(ref _minP, value); }
    public double PresencePenalty { get => _presencePenalty; set => SetEdit(ref _presencePenalty, value); }

    public string ExtraArgs { get => _extraArgs; set => SetEdit(ref _extraArgs, value); }

    /// <summary>One-line overview shown on the collapsed settings header.</summary>
    public string Summary
    {
        get
        {
            var alias = string.IsNullOrWhiteSpace(_alias) ? "(no alias)" : _alias;
            return $"{alias}  ·  ctx {_contextSize}  ·  ngl {_gpuLayers}  ·  {_host}:{_port}";
        }
    }

    // ---- Quick tune helpers -------------------------------------------------
    // The main window's Quick tune panel edits these; they write the real fields above.

    private static readonly int[] ContextPresets = { 32768, 65536, 131072, 262144 };
    private static readonly string[] KvTypes = { "q4_0", "q8_0", "f16" };

    /// <summary>0..3 for 32K/64K/128K/256K, or -1 for any other context size.</summary>
    public int ContextPresetIndex
    {
        get => Array.IndexOf(ContextPresets, _contextSize);
        set
        {
            if (value >= 0 && value < ContextPresets.Length) ContextSize = ContextPresets[value];
        }
    }

    /// <summary>0..2 for q4_0/q8_0/f16 when keys and values match, otherwise -1. Setting it sets both.</summary>
    public int KvTypeIndex
    {
        get
        {
            if (!string.Equals(_cacheTypeK, _cacheTypeV, StringComparison.OrdinalIgnoreCase)) return -1;
            return Array.FindIndex(KvTypes, t => string.Equals(t, _cacheTypeK, StringComparison.OrdinalIgnoreCase));
        }
        set
        {
            if (value < 0 || value >= KvTypes.Length) return;
            CacheTypeK = KvTypes[value];
            CacheTypeV = KvTypes[value];
        }
    }

    /// <summary>The GPU-layers slider (0..99). Values above 99 show as 99 and are left alone.</summary>
    public double GpuLayersValue
    {
        get => Math.Min(_gpuLayers, 99);
        set
        {
            var v = (int)Math.Round(value);
            if (v != Math.Min(_gpuLayers, 99)) GpuLayers = v;
        }
    }

    private int _layerCount;
    /// <summary>Layers in the model file (from its GGUF header), 0 when unknown. Not saved.</summary>
    public int LayerCount
    {
        get => _layerCount;
        set
        {
            if (SetProperty(ref _layerCount, value)) OnPropertyChanged(nameof(GpuLayersText));
        }
    }

    public string GpuLayersText
    {
        get
        {
            if (_layerCount > 0 && _gpuLayers >= _layerCount + 1) return $"{_gpuLayers} (all)";
            if (_layerCount > 0) return $"{_gpuLayers} of {_layerCount + 1}";
            return _gpuLayers >= 99 ? $"{_gpuLayers} (all)" : _gpuLayers.ToString(CultureInfo.InvariantCulture);
        }
    }

    /// <summary>Quick tune thinking segments in display order: Off, Low, Medium, Model default.</summary>
    public int QuickThinkingIndex
    {
        get => ThinkingIndex switch { 1 => 0, 2 => 1, 3 => 2, 0 => 3, _ => -1 };
        set
        {
            var mapped = value switch { 0 => 1, 1 => 2, 2 => 3, 3 => 0, _ => -1 };
            if (mapped >= 0 && mapped != ThinkingIndex) ThinkingIndex = mapped;
        }
    }

    /// <summary>Quick tune speculative segments: 0 = Off, 1 = On.</summary>
    public int SpeculativeIndex
    {
        get => _speculativeEnabled ? 1 : 0;
        set
        {
            if (value is 0 or 1) SpeculativeEnabled = value == 1;
        }
    }

    public string ContextLabel => Services.ModelNaming.ContextLabel(_contextSize);

    public string KvLabel => string.Equals(_cacheTypeK, _cacheTypeV, StringComparison.OrdinalIgnoreCase)
        ? _cacheTypeK
        : $"{_cacheTypeK} / {_cacheTypeV}";

    public string ThinkingLabel => ThinkingIndex >= 0 ? ThinkingLevels[ThinkingIndex] : "Custom";

    public string SpeculativeLabel => _speculativeEnabled && !string.IsNullOrWhiteSpace(_specType)
        ? $"{_specType}, n {_specDraftNMax}"
        : "Off";

    // One-line summaries for the tune sheet's section headers.
    public string CoreSummary => $"{(string.IsNullOrWhiteSpace(_alias) ? "no alias" : _alias)}, {_host}:{_port}, context {ContextLabel}, {_gpuLayers} GPU layers";
    public string KvSummary => $"{KvLabel}, {_parallel} slot{(_parallel == 1 ? string.Empty : "s")}{(_kvUnified ? ", unified" : string.Empty)}";
    public string SpeculativeSummary => SpeculativeLabel;
    public string SamplingSummary => _samplingEnabled
        ? string.Create(CultureInfo.InvariantCulture, $"temp {_temperature}, top-p {_topP}, top-k {_topK}, min-p {_minP}")
        : "Off, the model's own defaults";
    public string PerformanceSummary => string.Create(CultureInfo.InvariantCulture,
        $"batch {Or(_batchSize)}, u-batch {Or(_uBatchSize)}, threads {Or(_threads)} / {Or(_threadsBatch)} / {Or(_threadsHttp)}{(_nCpuMoe > 0 ? $", {_nCpuMoe} MoE layers on CPU" : string.Empty)}");
    public string RuntimeSummary
    {
        get
        {
            var parts = new System.Collections.Generic.List<string>();
            if (_jinja) parts.Add("jinja");
            if (_noMmap) parts.Add("no-mmap");
            if (_mlock) parts.Add("mlock");
            if (_perf) parts.Add("perf");
            parts.Add("thinking " + ThinkingLabel.ToLowerInvariant());
            if (!string.IsNullOrWhiteSpace(_chatTemplateFile)) parts.Add("custom template");
            return string.Join(", ", parts);
        }
    }
    public string ExtraArgsSummary => string.IsNullOrWhiteSpace(_extraArgs) ? "None" : _extraArgs.Trim();

    // ---- Multiple GPUs ---------------------------------------------------------------

    /// <summary>nvidia-smi GPU numbers this profile uses ("0,1"); empty = every GPU.</summary>
    public string GpuDevices { get => _gpuDevices; set => SetEdit(ref _gpuDevices, (value ?? string.Empty).Trim()); }

    /// <summary>--split-mode: empty (llama.cpp's default, layer), "layer", "row" or "none".</summary>
    public string SplitMode { get => _splitMode; set => SetEdit(ref _splitMode, (value ?? string.Empty).Trim()); }

    /// <summary>--tensor-split proportions such as "3,1"; empty = in proportion to free memory.</summary>
    public string TensorSplit { get => _tensorSplit; set => SetEdit(ref _tensorSplit, (value ?? string.Empty).Trim()); }

    /// <summary>--main-gpu as an nvidia-smi number; -1 = the first GPU in use.</summary>
    public int MainGpu { get => _mainGpu; set => SetEdit(ref _mainGpu, Math.Max(-1, value)); }

    /// <summary>Split mode choices for the tune sheet, in <see cref="SplitModeIndex"/> order.</summary>
    public IReadOnlyList<string> SplitModeChoices => AllSplitModeChoices;

    private static readonly IReadOnlyList<string> AllSplitModeChoices = new[]
    {
        "Layer (default): whole layers per GPU",
        "Row: each layer split across GPUs",
        "None: main GPU only"
    };

    /// <summary>0 = layer (no flag), 1 = row, 2 = none.</summary>
    public int SplitModeIndex
    {
        get => GpuPlanner.NormalizeMode(_splitMode) switch
        {
            GpuPlanner.ModeRow => 1,
            GpuPlanner.ModeNone => 2,
            _ => 0
        };
        set => SplitMode = value switch
        {
            1 => GpuPlanner.ModeRow,
            2 => GpuPlanner.ModeNone,
            _ => string.Empty
        };
    }

    /// <summary>True when the tensor split box holds something llama.cpp won't accept.</summary>
    public bool TensorSplitInvalid => !string.IsNullOrWhiteSpace(_tensorSplit) && GpuPlanner.FormatSplit(_tensorSplit) is null;

    /// <summary>"All GPUs, layer split" / "GPU 0 and 2, tensor split 3,1" / "GPU 1 only".</summary>
    public string GpuSummary
    {
        get
        {
            var devices = GpuPlanner.ParseDevices(_gpuDevices);
            var mode = GpuPlanner.NormalizeMode(_splitMode);
            if (mode == GpuPlanner.ModeNone)
                return _mainGpu >= 0 ? $"GPU {_mainGpu} only" : "Main GPU only";
            if (devices.Count == 1) return $"GPU {devices[0]} only";

            var which = devices.Count == 0 ? "All GPUs" : "GPU " + GpuPlanner.JoinIndices(devices);
            var split = GpuPlanner.FormatSplit(_tensorSplit) is { } ts ? $", tensor split {ts}" : string.Empty;
            return $"{which}, {mode} split{split}";
        }
    }

    private static string Or(int v) => v > 0 ? v.ToString(CultureInfo.InvariantCulture) : "default";

    private static readonly string[] DerivedNames =
    {
        nameof(ContextPresetIndex), nameof(KvTypeIndex), nameof(QuickThinkingIndex), nameof(SpeculativeIndex), nameof(GpuLayersValue), nameof(GpuLayersText),
        nameof(ContextLabel), nameof(KvLabel), nameof(ThinkingLabel), nameof(SpeculativeLabel),
        nameof(CoreSummary), nameof(KvSummary), nameof(SpeculativeSummary), nameof(SamplingSummary),
        nameof(PerformanceSummary), nameof(RuntimeSummary), nameof(ExtraArgsSummary),
        nameof(SplitModeIndex), nameof(TensorSplitInvalid), nameof(GpuSummary)
    };

    // ---- Load / commit -----------------------------------------------------
    public void LoadFrom(ModelConfig c)
    {
        IsConfigured = c.IsConfigured;
        ProfileName = c.ProfileName;
        Alias = c.Alias;
        Host = c.Host;
        Port = c.Port;
        GpuLayers = c.GpuLayers;
        FlashAttention = c.FlashAttention;
        ContextSize = c.ContextSize;
        GpuDevices = c.GpuDevices;
        SplitMode = c.SplitMode;
        TensorSplit = c.TensorSplit;
        MainGpu = c.MainGpu;

        SpeculativeEnabled = c.SpeculativeEnabled;
        SpecType = c.SpecType;
        SpecDraftNMax = c.SpecDraftNMax;

        CacheTypeK = c.CacheTypeK;
        CacheTypeV = c.CacheTypeV;
        KvUnified = c.KvUnified;

        Parallel = c.Parallel;
        BatchSize = c.BatchSize;
        UBatchSize = c.UBatchSize;
        Threads = c.Threads;
        ThreadsBatch = c.ThreadsBatch;
        ThreadsHttp = c.ThreadsHttp;

        NCpuMoe = c.NCpuMoe;
        CacheReuse = c.CacheReuse;
        ChatTemplateKwargs = c.ChatTemplateKwargs;
        ChatTemplateFile = c.ChatTemplateFile;

        NoMmap = c.NoMmap;
        Mlock = c.Mlock;
        Jinja = c.Jinja;
        Perf = c.Perf;

        SamplingEnabled = c.SamplingEnabled;
        Temperature = c.Temperature;
        TopP = c.TopP;
        TopK = c.TopK;
        MinP = c.MinP;
        PresencePenalty = c.PresencePenalty;

        ExtraArgs = c.ExtraArgs;

        IsDirty = false;
    }

    public ModelConfig ToModel() => new()
    {
        FileName = FileName,
        ProfileName = ProfileName,
        IsConfigured = IsConfigured,
        Alias = Alias,
        Host = Host,
        Port = Port,
        GpuLayers = GpuLayers,
        FlashAttention = FlashAttention,
        ContextSize = ContextSize,
        GpuDevices = GpuDevices,
        SplitMode = SplitMode,
        TensorSplit = TensorSplit,
        MainGpu = MainGpu,
        SpeculativeEnabled = SpeculativeEnabled,
        SpecType = SpecType,
        SpecDraftNMax = SpecDraftNMax,
        CacheTypeK = CacheTypeK,
        CacheTypeV = CacheTypeV,
        KvUnified = KvUnified,
        Parallel = Parallel,
        BatchSize = BatchSize,
        UBatchSize = UBatchSize,
        Threads = Threads,
        ThreadsBatch = ThreadsBatch,
        ThreadsHttp = ThreadsHttp,
        NCpuMoe = NCpuMoe,
        CacheReuse = CacheReuse,
        ChatTemplateKwargs = ChatTemplateKwargs,
        ChatTemplateFile = ChatTemplateFile,
        NoMmap = NoMmap,
        Mlock = Mlock,
        Jinja = Jinja,
        Perf = Perf,
        SamplingEnabled = SamplingEnabled,
        Temperature = Temperature,
        TopP = TopP,
        TopK = TopK,
        MinP = MinP,
        PresencePenalty = PresencePenalty,
        ExtraArgs = ExtraArgs
    };

    /// <summary>Set a field and, if it changed, flag the VM dirty.</summary>
    private bool SetEdit<T>(ref T field, T value, [CallerMemberName] string? name = null)
    {
        if (!SetProperty(ref field, value, name)) return false;

        IsDirty = true;
        if (name is nameof(Alias) or nameof(ContextSize) or nameof(GpuLayers)
            or nameof(Host) or nameof(Port))
            OnPropertyChanged(nameof(Summary));
        foreach (var derived in DerivedNames) OnPropertyChanged(derived);
        return true;
    }
}
