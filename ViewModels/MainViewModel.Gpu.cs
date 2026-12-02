using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using LlamaLauncher.Mvvm;
using LlamaLauncher.Services;

namespace LlamaLauncher.ViewModels;

/// <summary>
/// The Setup "Graphics card" picker: which NVIDIA RTX card (and memory size) the fit
/// checks in the Garage, Quick tune and tune sheet measure against.
/// </summary>
public sealed partial class MainViewModel
{
    private const string AutoSeriesLabel = "Detect automatically (nvidia-smi)";
    private const string CustomSeriesLabel = "Other card (enter memory size)";

    /// <summary>Within this many GB, a picked card and the detected card are taken to be the same card.</summary>
    private const double SameCardToleranceGb = 1.0;

    private bool _suppressGpuRefresh;

    public RelayCommand UseDetectedGpuCommand { get; private set; } = null!;

    private void InitializeGpuCommands()
    {
        UseDetectedGpuCommand = new RelayCommand(_ => UseDetectedGpu(), _ => Telemetry.GpuAvailable);
    }

    // ---- Choices ------------------------------------------------------------------------

    /// <summary>"Detect automatically", then each series in <see cref="GpuCatalog.Series"/>, then "Other card".</summary>
    public IReadOnlyList<string> GpuSeriesChoices { get; } =
        new[] { AutoSeriesLabel }.Concat(GpuCatalog.Series).Concat(new[] { CustomSeriesLabel }).ToList();

    private int CustomSeriesIndex => GpuSeriesChoices.Count - 1;

    private int _gpuSeriesIndex;
    /// <summary>0 = detect automatically, last = enter the memory size, otherwise a card series.</summary>
    public int GpuSeriesIndex
    {
        get => _gpuSeriesIndex;
        set
        {
            if (value < 0 || value >= GpuSeriesChoices.Count) return;
            if (!SetProperty(ref _gpuSeriesIndex, value)) return;

            FillGpuCardChoices();
            SetSelectedGpuCardSilently(PreferredCardIn(GpuCardChoices));
            OnPropertyChanged(nameof(IsGpuSeriesPicked));
            OnPropertyChanged(nameof(IsCustomGpu));
            OnGpuCapacityChanged();
        }
    }

    /// <summary>True when a series is chosen, so the card list is shown.</summary>
    public bool IsGpuSeriesPicked => _gpuSeriesIndex > 0 && _gpuSeriesIndex < CustomSeriesIndex;

    /// <summary>True when the memory size is typed in.</summary>
    public bool IsCustomGpu => _gpuSeriesIndex == CustomSeriesIndex;

    private IReadOnlyList<GpuCard> _gpuCardChoices = Array.Empty<GpuCard>();
    /// <summary>The cards in the chosen series (empty for auto and custom).</summary>
    public IReadOnlyList<GpuCard> GpuCardChoices { get => _gpuCardChoices; private set => SetProperty(ref _gpuCardChoices, value); }

    private GpuCard? _selectedGpuCard;
    public GpuCard? SelectedGpuCard
    {
        get => _selectedGpuCard;
        set
        {
            // The ComboBox sends null while its list is swapped; keep the last real pick.
            if (value is null && IsGpuSeriesPicked) return;
            if (SetProperty(ref _selectedGpuCard, value)) OnGpuCapacityChanged();
        }
    }

    private double _customGpuMemoryGb = 16;
    /// <summary>Card memory in GB for "Other card".</summary>
    public double CustomGpuMemoryGb
    {
        get => _customGpuMemoryGb;
        set
        {
            if (double.IsNaN(value) || value <= 0) return;
            if (SetProperty(ref _customGpuMemoryGb, Math.Min(value, 1024)) && IsCustomGpu) OnGpuCapacityChanged();
        }
    }

    // ---- What the fit checks use ---------------------------------------------------------

    /// <summary>
    /// The card memory the fit checks measure against, in GB, or 0 when it is unknown
    /// (automatic detection with no NVIDIA card found).
    /// </summary>
    public double CardCapacityGb
    {
        get
        {
            var detected = Telemetry.GpuTotalGb;
            double picked;
            if (IsCustomGpu) picked = _customGpuMemoryGb;
            else if (IsGpuSeriesPicked && _selectedGpuCard is not null) picked = _selectedGpuCard.MemoryGb;
            else return detected;

            // When the picked size matches the card nvidia-smi sees, use the exact usable figure
            // it reports (16311 MiB on a "16 GB" card) rather than the round number.
            return detected > 0 && Math.Abs(detected - picked) < SameCardToleranceGb ? detected : picked;
        }
    }

    private string _gpuFitSummary = string.Empty;
    /// <summary>One line under the picker saying which size the fit checks use.</summary>
    public string GpuFitSummary { get => _gpuFitSummary; private set => SetProperty(ref _gpuFitSummary, value); }

    private string _gpuMismatchText = string.Empty;
    /// <summary>A warning when the picked card's size differs from the card nvidia-smi reads; empty otherwise.</summary>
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
        var ci = CultureInfo.InvariantCulture;
        var detected = Telemetry.GpuTotalGb;
        var capacity = CardCapacityGb;

        if (IsCustomGpu)
            GpuFitSummary = string.Format(ci, "Fit checks use {0:0.#} GB.", capacity);
        else if (IsGpuSeriesPicked && _selectedGpuCard is { } card)
            GpuFitSummary = string.Format(ci, "Fit checks use {0:0.#} GB: {1}.", capacity, card.DisplayName);
        else if (detected > 0)
            GpuFitSummary = string.Format(ci, "Fit checks use {0:0.#} GB, the card nvidia-smi found.", detected);
        else
            GpuFitSummary = "No NVIDIA card detected. Pick your card so the Garage can check what fits.";

        var pickedSomething = IsCustomGpu || (IsGpuSeriesPicked && _selectedGpuCard is not null);
        GpuMismatchText = pickedSomething && detected > 0 && Math.Abs(detected - capacity) >= SameCardToleranceGb
            ? string.Format(ci,
                "nvidia-smi reports {0:0.#} GB on GPU {1}. Check that the card picked here is the one llama-server uses.",
                detected, _gpuIndex)
            : string.Empty;

        UseDetectedGpuCommand?.RaiseCanExecuteChanged();
    }

    private void OnGpuCapacityChanged()
    {
        UpdateGpuTexts();
        if (_suppressGpuRefresh) return;
        RefreshGarage();
        OnEditorChanged();
    }

    /// <summary>Picks the listed card that nvidia-smi sees, or enters its size if it isn't listed.</summary>
    private void UseDetectedGpu()
    {
        if (!Telemetry.GpuAvailable) return;
        var detectedGb = Telemetry.GpuTotalGb;
        var match = GpuCatalog.Match(Telemetry.GpuName, detectedGb);

        _suppressGpuRefresh = true;
        try
        {
            if (match is not null)
            {
                GpuSeriesIndex = SeriesIndexOf(match);
                SelectedGpuCard = GpuCardChoices.FirstOrDefault(c => c.Id == match.Id);
            }
            else
            {
                CustomGpuMemoryGb = Math.Round(detectedGb, 1);
                GpuSeriesIndex = CustomSeriesIndex;
            }
        }
        finally
        {
            _suppressGpuRefresh = false;
        }
        OnGpuCapacityChanged();
    }

    // ---- Load / save --------------------------------------------------------------------

    /// <summary>Restores the picker from the config without refreshing the Garage (the scan does that).</summary>
    private void LoadGpuSettings()
    {
        _customGpuMemoryGb = _config.CustomGpuMemoryGb > 0 ? _config.CustomGpuMemoryGb : 16;

        var id = _config.GpuCardId ?? GpuCatalog.AutoId;
        var card = GpuCatalog.Find(id);
        if (string.Equals(id, GpuCatalog.CustomId, StringComparison.OrdinalIgnoreCase))
        {
            _gpuSeriesIndex = CustomSeriesIndex;
            _selectedGpuCard = null;
        }
        else if (card is not null)
        {
            _gpuSeriesIndex = SeriesIndexOf(card);
            _selectedGpuCard = card;
        }
        else
        {
            _gpuSeriesIndex = 0;
            _selectedGpuCard = null;
        }

        FillGpuCardChoices();
        if (card is not null)
            _selectedGpuCard = GpuCardChoices.FirstOrDefault(c => c.Id == card.Id) ?? card;

        OnPropertyChanged(nameof(CustomGpuMemoryGb));
        OnPropertyChanged(nameof(GpuSeriesIndex));
        OnPropertyChanged(nameof(IsGpuSeriesPicked));
        OnPropertyChanged(nameof(IsCustomGpu));
        OnPropertyChanged(nameof(SelectedGpuCard));
        UpdateGpuTexts();
    }

    private void SaveGpuSettings()
    {
        _config.CustomGpuMemoryGb = _customGpuMemoryGb;
        _config.GpuCardId = IsCustomGpu
            ? GpuCatalog.CustomId
            : IsGpuSeriesPicked && _selectedGpuCard is not null
                ? _selectedGpuCard.Id
                : GpuCatalog.AutoId;
    }

    // ---- Helpers --------------------------------------------------------------------------

    private int SeriesIndexOf(GpuCard card)
    {
        for (var i = 0; i < GpuCatalog.Series.Count; i++)
            if (string.Equals(GpuCatalog.Series[i], card.Series, StringComparison.Ordinal))
                return i + 1; // index 0 is "Detect automatically"
        return 0;
    }

    private void FillGpuCardChoices()
        => GpuCardChoices = IsGpuSeriesPicked
            ? GpuCatalog.InSeries(GpuSeriesChoices[_gpuSeriesIndex])
            : Array.Empty<GpuCard>();

    /// <summary>The detected card if it is in this list, otherwise the first card, or null for an empty list.</summary>
    private GpuCard? PreferredCardIn(IReadOnlyList<GpuCard> cards)
    {
        if (cards.Count == 0) return null;
        var detected = GpuCatalog.Match(Telemetry.GpuName, Telemetry.GpuTotalGb);
        return cards.FirstOrDefault(c => detected is not null && c.Id == detected.Id) ?? cards[0];
    }

    private void SetSelectedGpuCardSilently(GpuCard? card)
    {
        _selectedGpuCard = card;
        OnPropertyChanged(nameof(SelectedGpuCard));
    }
}
