using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Globalization;
using System.Linq;
using LlamaLauncher.Models;
using LlamaLauncher.Mvvm;
using LlamaLauncher.Services;

namespace LlamaLauncher.ViewModels;

/// <summary>
/// The machine's graphics cards: the Setup "Graphics cards" list (or automatic detection),
/// and the tune sheet's per-profile GPU choices. Fit checks in the Garage, Quick tune and
/// tune sheet measure against the GPUs each profile uses.
/// </summary>
public sealed partial class MainViewModel
{
    /// <summary>Within this many GB, a listed card and the detected card are taken to be the same card.</summary>
    private const double SameCardToleranceGb = 1.0;

    private static readonly CultureInfo GpuCi = CultureInfo.InvariantCulture;

    private bool _suppressGpuRefresh;

    public RelayCommand UseDetectedGpuCommand { get; private set; } = null!;
    public RelayCommand AddGpuSlotCommand { get; private set; } = null!;

    private void InitializeGpuCommands()
    {
        UseDetectedGpuCommand = new RelayCommand(_ => UseDetectedGpus(), _ => Telemetry.GpuCount > 0);
        AddGpuSlotCommand = new RelayCommand(_ => AddGpuSlot());
    }

    // ---- Setup: the machine's cards ---------------------------------------------------------

    /// <summary>The picked cards, one line per card model with a count.</summary>
    public ObservableCollection<GpuSlotViewModel> GpuSlots { get; } = new();

    private bool _gpuAutoDetect = true;
    /// <summary>True to use the GPUs nvidia-smi reports; false to use <see cref="GpuSlots"/>.</summary>
    public bool GpuAutoDetect
    {
        get => _gpuAutoDetect;
        set
        {
            if (!SetProperty(ref _gpuAutoDetect, value)) return;
            if (!value && GpuSlots.Count == 0) SeedGpuSlots();
            OnPropertyChanged(nameof(IsGpuListShown));
            OnRigChanged();
        }
    }

    /// <summary>True when the card list is shown (automatic detection is off).</summary>
    public bool IsGpuListShown => !_gpuAutoDetect;

    /// <summary>
    /// The machine's GPUs in nvidia-smi order: as detected, or as listed in Setup. A listed
    /// card within 1 GB of the detected card in the same position takes nvidia-smi's exact
    /// figure (16311 MiB on a "16 GB" card). Empty when nothing is listed or detected.
    /// </summary>
    public IReadOnlyList<RigGpu> CurrentRig()
    {
        var detected = Telemetry.DetectedGpus;
        if (_gpuAutoDetect) return detected;

        var rig = new List<RigGpu>();
        foreach (var slot in GpuSlots)
            for (var k = 0; k < slot.Count; k++)
                if (slot.MemoryGb > 0) rig.Add(new RigGpu(rig.Count, slot.CardName, slot.MemoryGb));

        if (detected.Count == rig.Count)
            for (var i = 0; i < rig.Count; i++)
                if (Math.Abs(detected[i].MemoryGb - rig[i].MemoryGb) < SameCardToleranceGb)
                    rig[i] = rig[i] with { MemoryGb = detected[i].MemoryGb };

        return rig;
    }

    /// <summary>True with two or more GPUs, which shows the tune sheet's GPUs section.</summary>
    public bool IsMultiGpu => CurrentRig().Count > 1;

    private string _gpuFitSummary = string.Empty;
    /// <summary>One line under the card list saying what the fit checks use.</summary>
    public string GpuFitSummary { get => _gpuFitSummary; private set => SetProperty(ref _gpuFitSummary, value); }

    private string _gpuMismatchText = string.Empty;
    /// <summary>A warning when the listed cards differ from what nvidia-smi reads; empty otherwise.</summary>
    public string GpuMismatchText
    {
        get => _gpuMismatchText;
        private set
        {
            if (SetProperty(ref _gpuMismatchText, value)) OnPropertyChanged(nameof(HasGpuMismatch));
        }
    }

    public bool HasGpuMismatch => !string.IsNullOrEmpty(_gpuMismatchText);

    private void UpdateGpuTexts()
    {
        var rig = CurrentRig();
        var total = rig.Sum(g => g.MemoryGb);
        var detected = Telemetry.DetectedGpus;

        if (_gpuAutoDetect)
        {
            GpuFitSummary = rig.Count switch
            {
                0 => "No NVIDIA card detected. Turn off Detect automatically and add your cards so the Garage can check what fits.",
                1 => string.Format(GpuCi, "Fit checks use {0:0.#} GB, the card nvidia-smi found.", total),
                _ => string.Format(GpuCi,
                    "Fit checks use {0} GPUs, {1:0} GB in all, as nvidia-smi found them. Each model picks its GPUs in the tune sheet.",
                    rig.Count, total)
            };
        }
        else if (rig.Count == 0)
        {
            GpuFitSummary = "Add your cards so the Garage can check what fits.";
        }
        else
        {
            var lines = string.Join(" + ", GpuSlots.Select(s => s.Describe()));
            GpuFitSummary = rig.Count == 1
                ? string.Format(GpuCi, "Fit checks use {0:0.#} GB: {1}.", total, lines)
                : string.Format(GpuCi, "Fit checks use {0} GPUs, {1:0} GB in all: {2}.", rig.Count, total, lines);
        }

        GpuMismatchText = _gpuAutoDetect || detected.Count == 0 ? string.Empty : MismatchText(rig, detected);
        UseDetectedGpuCommand?.RaiseCanExecuteChanged();
        OnPropertyChanged(nameof(IsMultiGpu));
    }

    private static string MismatchText(IReadOnlyList<RigGpu> listed, IReadOnlyList<RigGpu> detected)
    {
        if (listed.Count != detected.Count)
            return string.Format(GpuCi,
                "nvidia-smi sees {0} GPU{1} ({2:0} GB); the list here has {3} ({4:0} GB). Press Use detected, or check the counts.",
                detected.Count, detected.Count == 1 ? string.Empty : "s", detected.Sum(g => g.MemoryGb),
                listed.Count, listed.Sum(g => g.MemoryGb));

        for (var i = 0; i < listed.Count; i++)
            if (Math.Abs(listed[i].MemoryGb - detected[i].MemoryGb) >= SameCardToleranceGb)
                return string.Format(GpuCi,
                    "GPU {0}: nvidia-smi reports {1:0.#} GB, the list says {2:0.#} GB. List the cards in nvidia-smi order (by PCI slot).",
                    detected[i].Index, detected[i].MemoryGb, listed[i].MemoryGb);

        return string.Empty;
    }

    /// <summary>Called when the card list, detection, or anything nvidia-smi reports changes.</summary>
    private void OnRigChanged()
    {
        UpdateGpuTexts();
        SyncEditorGpuOptions(force: true);
        if (_suppressGpuRefresh) return;
        RefreshGarage();
        OnEditorChanged();
    }

    private GpuSlotViewModel NewGpuSlot() => new(OnRigChanged, RemoveGpuSlot);

    private void AddGpuSlot()
    {
        var slot = NewGpuSlot();
        if (GpuSlots.Count > 0)
            slot.LoadFrom(GpuSlots[^1].ToConfig()); // most rigs repeat a card; start from the last line
        GpuSlots.Add(slot);
        OnRigChanged();
    }

    private void RemoveGpuSlot(GpuSlotViewModel slot)
    {
        if (!GpuSlots.Remove(slot)) return;
        if (GpuSlots.Count == 0)
        {
            GpuAutoDetect = true; // nothing listed: fall back to detection
            return;
        }
        OnRigChanged();
    }

    /// <summary>First lines when detection is turned off: what nvidia-smi sees, or one card to change.</summary>
    private void SeedGpuSlots()
    {
        var detected = Telemetry.DetectedGpus;
        if (detected.Count > 0)
        {
            FillSlotsFrom(detected);
            return;
        }
        GpuSlots.Add(NewGpuSlot());
    }

    /// <summary>Lists the cards nvidia-smi sees, one line per run of the same card.</summary>
    private void UseDetectedGpus()
    {
        var detected = Telemetry.DetectedGpus;
        if (detected.Count == 0) return;

        _suppressGpuRefresh = true;
        try
        {
            FillSlotsFrom(detected);
            GpuAutoDetect = false;
        }
        finally
        {
            _suppressGpuRefresh = false;
        }
        OnRigChanged();
    }

    private void FillSlotsFrom(IReadOnlyList<RigGpu> detected)
    {
        GpuSlots.Clear();
        GpuSlotViewModel? last = null;
        string? lastKey = null;
        foreach (var gpu in detected)
        {
            var match = GpuCatalog.Match(gpu.Name, gpu.MemoryGb);
            var key = match?.Id ?? "custom:" + Math.Round(gpu.MemoryGb, 1).ToString(GpuCi);
            if (last is not null && key == lastKey)
            {
                var grown = last.ToConfig();
                grown.Count++;
                last.LoadFrom(grown);
                continue;
            }

            var slot = NewGpuSlot();
            if (match is not null) slot.LoadCard(match, 1);
            else slot.LoadCustom(gpu.MemoryGb, 1);
            GpuSlots.Add(slot);
            last = slot;
            lastKey = key;
        }
    }

    // ---- Load / save --------------------------------------------------------------------

    /// <summary>Restores the card list from the config without refreshing the Garage (the scan does that).</summary>
    private void LoadGpuSettings()
    {
        var saved = _config.GpuCards ?? new List<GpuSlotConfig>();

        // Version 2.2 saved a single card.
        if (saved.Count == 0 && !string.IsNullOrWhiteSpace(_config.GpuCardId))
            saved = new List<GpuSlotConfig>
            {
                new() { CardId = _config.GpuCardId, CustomMemoryGb = _config.CustomGpuMemoryGb, Count = 1 }
            };

        GpuSlots.Clear();
        foreach (var s in saved.Where(s => s is not null))
        {
            var slot = NewGpuSlot();
            slot.LoadFrom(s);
            GpuSlots.Add(slot);
        }

        _gpuAutoDetect = GpuSlots.Count == 0;
        OnPropertyChanged(nameof(GpuAutoDetect));
        OnPropertyChanged(nameof(IsGpuListShown));
        UpdateGpuTexts();
    }

    private void SaveGpuSettings()
    {
        _config.GpuCards = _gpuAutoDetect ? new List<GpuSlotConfig>() : GpuSlots.Select(s => s.ToConfig()).ToList();
        _config.GpuCardId = GpuCatalog.AutoId; // the list above replaces the single-card setting
    }

    // ---- Tune sheet: which GPUs this profile uses -------------------------------------------

    /// <summary>One check box per GPU in the machine.</summary>
    public ObservableCollection<GpuUseOption> EditorGpuOptions { get; } = new();

    private IReadOnlyList<string> _editorMainGpuChoices = new[] { "Automatic (first GPU in use)" };
    /// <summary>"Automatic", then one entry per GPU.</summary>
    public IReadOnlyList<string> EditorMainGpuChoices
    {
        get => _editorMainGpuChoices;
        private set => SetProperty(ref _editorMainGpuChoices, value);
    }

    /// <summary>0 = automatic; otherwise the GPU at that position in the machine (minus one).</summary>
    public int EditorMainGpuIndex
    {
        get
        {
            if (Editor is null || Editor.MainGpu < 0) return 0;
            var rig = CurrentRig();
            for (var i = 0; i < rig.Count; i++)
                if (rig[i].Index == Editor.MainGpu) return i + 1;
            return 0;
        }
        set
        {
            if (Editor is null || value < 0) return;
            var rig = CurrentRig();
            Editor.MainGpu = value == 0 || value > rig.Count ? -1 : rig[value - 1].Index;
        }
    }

    private string _editorGpuPlanText = string.Empty;
    /// <summary>"Across GPU 0 and 1, split by layer in proportion to each card's memory."</summary>
    public string EditorGpuPlanText { get => _editorGpuPlanText; private set => SetProperty(ref _editorGpuPlanText, value); }

    private ModelConfigViewModel? _gpuOptionsEditor;

    /// <summary>
    /// Keeps the GPU check boxes in step with the profile. They are only rebuilt for a new
    /// profile or a changed machine (rebuilding while a box is being clicked would lose the click).
    /// </summary>
    private void SyncEditorGpuOptions(bool force = false)
    {
        var rig = CurrentRig();
        var devices = GpuPlanner.ParseDevices(Editor?.GpuDevices);
        bool Uses(int index) => devices.Count == 0 || devices.Contains(index);

        var sameShape = EditorGpuOptions.Count == rig.Count
                        && EditorGpuOptions.Select(o => o.Index).SequenceEqual(rig.Select(g => g.Index));
        if (force || !ReferenceEquals(_gpuOptionsEditor, Editor) || !sameShape)
        {
            _gpuOptionsEditor = Editor;
            EditorGpuOptions.Clear();
            if (Editor is not null)
                foreach (var g in rig)
                    EditorGpuOptions.Add(new GpuUseOption(g.Index,
                        string.Format(GpuCi, "GPU {0} · {1} · {2:0} GB", g.Index, g.Name, g.MemoryGb),
                        Uses(g.Index), OnGpuUseToggled));

            EditorMainGpuChoices = new[] { "Automatic (first GPU in use)" }
                .Concat(rig.Select(g => string.Format(GpuCi, "GPU {0} · {1}", g.Index, g.Name)))
                .ToList();
        }
        else
        {
            foreach (var option in EditorGpuOptions) option.SetCheckedSilently(Uses(option.Index));
        }

        OnPropertyChanged(nameof(EditorMainGpuIndex));
        EditorGpuPlanText = Editor is null ? string.Empty : GpuPlanner.Plan(rig, Editor.ToModel()).Describe();
    }

    private void OnGpuUseToggled(GpuUseOption option)
    {
        if (Editor is null) return;
        var chosen = EditorGpuOptions.Where(o => o.IsChecked).Select(o => o.Index).ToList();
        if (chosen.Count == 0)
        {
            option.SetCheckedSilently(true); // a model needs at least one GPU
            return;
        }
        Editor.GpuDevices = chosen.Count == EditorGpuOptions.Count ? string.Empty : string.Join(",", chosen);
    }

    /// <summary>nvidia-smi numbers for the gauges to combine while this profile runs (null = all GPUs).</summary>
    private IReadOnlyCollection<int>? MonitoredGpusFor(ModelConfig cfg)
    {
        var plan = GpuPlanner.Plan(CurrentRig(), cfg);
        if (plan.Unknown) return null;
        if (plan.Mode == GpuPlanner.ModeNone && plan.Main is not null) return new[] { plan.Main.Index };
        return string.IsNullOrWhiteSpace(cfg.GpuDevices) ? null : plan.Gpus.Select(g => g.Index).ToList();
    }
}
