using LlamaLauncher.Mvvm;

namespace LlamaLauncher.ViewModels;

/// <summary>One profile tile in the Garage.</summary>
public sealed class ModelListItem : ObservableObject
{
    private bool _isConfigured;

    public ModelListItem(string profileName, string fileName, bool isConfigured)
    {
        ProfileName = profileName;
        FileName = fileName;
        _isConfigured = isConfigured;
    }

    /// <summary>The profile's unique name (dictionary key).</summary>
    public string ProfileName { get; }

    /// <summary>The .gguf file this profile launches.</summary>
    public string FileName { get; }

    public bool IsConfigured
    {
        get => _isConfigured;
        set
        {
            if (SetProperty(ref _isConfigured, value)) OnPropertyChanged(nameof(NeedsSetup));
        }
    }

    public bool NeedsSetup => !_isConfigured;

    private string _family = string.Empty;
    /// <summary>"Qwen", "Gemma", "gpt-oss"... plus " MoE" for mixture-of-experts files.</summary>
    public string Family { get => _family; set => SetProperty(ref _family, value); }

    private string _quant = string.Empty;
    public string Quant { get => _quant; set => SetProperty(ref _quant, value); }

    private string _contextLabel = string.Empty;
    public string ContextLabel { get => _contextLabel; set => SetProperty(ref _contextLabel, value); }

    private string _extraChip = string.Empty;
    /// <summary>A third chip such as "8 on CPU", or empty.</summary>
    public string ExtraChip { get => _extraChip; set { if (SetProperty(ref _extraChip, value)) OnPropertyChanged(nameof(HasExtraChip)); } }

    public bool HasExtraChip => !string.IsNullOrEmpty(_extraChip);

    private double _fileSizeGb;
    public double FileSizeGb { get => _fileSizeGb; set { if (SetProperty(ref _fileSizeGb, value)) OnPropertyChanged(nameof(FileSizeText)); } }

    public string FileSizeText => $"{_fileSizeGb:0.0} GB";

    private double _fitWeightsGb;
    /// <summary>Weights plus overhead for the fit bar, in GB.</summary>
    public double FitWeightsGb { get => _fitWeightsGb; set => SetProperty(ref _fitWeightsGb, value); }

    private double _fitCacheGb;
    public double FitCacheGb { get => _fitCacheGb; set => SetProperty(ref _fitCacheGb, value); }

    private double _capacityGb = 16;
    public double CapacityGb { get => _capacityGb; set => SetProperty(ref _capacityGb, value); }

    private string _fitLabel = string.Empty;
    /// <summary>"Fits", "Tight", "Over", or "Estimate" when the card size is unknown.</summary>
    public string FitLabel { get => _fitLabel; set => SetProperty(ref _fitLabel, value); }

    private string _fitText = string.Empty;
    /// <summary>"14.5 / 16 GB" (or "about 14.5 GB" without a card).</summary>
    public string FitText { get => _fitText; set => SetProperty(ref _fitText, value); }

    private bool _isTight;
    public bool IsTight { get => _isTight; set => SetProperty(ref _isTight, value); }

    private bool _isOver;
    public bool IsOver { get => _isOver; set => SetProperty(ref _isOver, value); }

    private bool _fits;
    public bool Fits { get => _fits; set => SetProperty(ref _fits, value); }

    private bool _isRunning;
    public bool IsRunning { get => _isRunning; set => SetProperty(ref _isRunning, value); }

    private string _fitTooltip = string.Empty;
    public string FitTooltip { get => _fitTooltip; set => SetProperty(ref _fitTooltip, value); }
}
