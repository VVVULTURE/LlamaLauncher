using System;
using System.Collections.Generic;
using System.Linq;
using LlamaLauncher.Models;
using LlamaLauncher.Mvvm;
using LlamaLauncher.Services;

namespace LlamaLauncher.ViewModels;

/// <summary>
/// One line of the Setup "Graphics cards" list: a series, a card and memory size from the
/// catalog (or a typed-in size), and how many of that card the machine has.
/// </summary>
public sealed class GpuSlotViewModel : ObservableObject
{
    public const string CustomSeriesLabel = "Other card (enter memory size)";
    public const int MaxCount = 16;

    private readonly Action _changed;

    /// <param name="changed">Called after anything on the line changes.</param>
    /// <param name="remove">Called with this line when its Remove button is pressed.</param>
    public GpuSlotViewModel(Action changed, Action<GpuSlotViewModel> remove)
    {
        _changed = changed;
        RemoveCommand = new RelayCommand(_ => remove(this));
        FillCardChoices();
        _selectedCard = CardChoices.Count > 0 ? CardChoices[0] : null;
    }

    public RelayCommand RemoveCommand { get; }

    /// <summary>Each catalog series, then "Other card".</summary>
    public static IReadOnlyList<string> AllSeriesChoices { get; } =
        GpuCatalog.Series.Concat(new[] { CustomSeriesLabel }).ToList();

    /// <summary>Instance copy of <see cref="AllSeriesChoices"/> for XAML bindings.</summary>
    public IReadOnlyList<string> SeriesChoices => AllSeriesChoices;

    private static int CustomSeriesIndex => AllSeriesChoices.Count - 1;

    private int _seriesIndex;
    public int SeriesIndex
    {
        get => _seriesIndex;
        set
        {
            if (value < 0 || value >= AllSeriesChoices.Count) return;
            if (!SetProperty(ref _seriesIndex, value)) return;

            FillCardChoices();
            _selectedCard = CardChoices.Count > 0 ? CardChoices[0] : null;
            OnPropertyChanged(nameof(SelectedCard));
            OnPropertyChanged(nameof(IsCustom));
            OnPropertyChanged(nameof(IsCatalog));
            _changed();
        }
    }

    /// <summary>True when the memory size is typed in.</summary>
    public bool IsCustom => _seriesIndex == CustomSeriesIndex;

    /// <summary>True when the card comes from the list.</summary>
    public bool IsCatalog => !IsCustom;

    private IReadOnlyList<GpuCard> _cardChoices = Array.Empty<GpuCard>();
    public IReadOnlyList<GpuCard> CardChoices { get => _cardChoices; private set => SetProperty(ref _cardChoices, value); }

    private GpuCard? _selectedCard;
    public GpuCard? SelectedCard
    {
        get => _selectedCard;
        set
        {
            // The ComboBox sends null while its list is swapped; keep the last real pick.
            if (value is null && IsCatalog) return;
            if (SetProperty(ref _selectedCard, value)) _changed();
        }
    }

    private double _customMemoryGb = 16;
    public double CustomMemoryGb
    {
        get => _customMemoryGb;
        set
        {
            if (double.IsNaN(value) || value <= 0) return;
            if (SetProperty(ref _customMemoryGb, Math.Min(value, 1024)) && IsCustom) _changed();
        }
    }

    private int _count = 1;
    /// <summary>How many of this card (1 to 16).</summary>
    public int Count
    {
        get => _count;
        set
        {
            if (SetProperty(ref _count, Math.Clamp(value, 1, MaxCount))) _changed();
        }
    }

    /// <summary>Memory per card in GB, or 0 when no card is chosen.</summary>
    public double MemoryGb => IsCustom ? _customMemoryGb : _selectedCard?.MemoryGb ?? 0;

    /// <summary>Card name for display.</summary>
    public string CardName => IsCustom
        ? $"GPU with {_customMemoryGb:0.#} GB"
        : _selectedCard?.Name ?? "GPU";

    /// <summary>"2 × RTX 5060 Ti · 16 GB".</summary>
    public string Describe()
    {
        var one = IsCustom ? CardName : _selectedCard?.DisplayName ?? "GPU";
        return _count > 1 ? $"{_count} × {one}" : one;
    }

    // ---- Load / save ----------------------------------------------------------------

    /// <summary>Sets the line from saved settings without raising the change callback.</summary>
    public void LoadFrom(GpuSlotConfig slot)
    {
        _count = Math.Clamp(slot.Count, 1, MaxCount);
        _customMemoryGb = slot.CustomMemoryGb > 0 ? slot.CustomMemoryGb : 16;

        var card = GpuCatalog.Find(slot.CardId);
        if (card is null)
        {
            // "custom", or an id from a newer catalog: keep the size, as a typed-in card.
            _seriesIndex = CustomSeriesIndex;
            _selectedCard = null;
        }
        else
        {
            _seriesIndex = SeriesIndexOf(card);
            FillCardChoices();
            _selectedCard = CardChoices.FirstOrDefault(c => c.Id == card.Id) ?? card;
        }
        if (card is null) FillCardChoices();

        OnPropertyChanged(nameof(SeriesIndex));
        OnPropertyChanged(nameof(SelectedCard));
        OnPropertyChanged(nameof(CustomMemoryGb));
        OnPropertyChanged(nameof(Count));
        OnPropertyChanged(nameof(IsCustom));
        OnPropertyChanged(nameof(IsCatalog));
    }

    /// <summary>Sets the line to a catalog card without raising the change callback.</summary>
    public void LoadCard(GpuCard card, int count) => LoadFrom(new GpuSlotConfig { CardId = card.Id, Count = count });

    /// <summary>Sets the line to a typed-in size without raising the change callback.</summary>
    public void LoadCustom(double memoryGb, int count)
        => LoadFrom(new GpuSlotConfig { CardId = GpuCatalog.CustomId, CustomMemoryGb = Math.Round(memoryGb, 1), Count = count });

    public GpuSlotConfig ToConfig() => new()
    {
        CardId = IsCustom ? GpuCatalog.CustomId : _selectedCard?.Id ?? GpuCatalog.CustomId,
        CustomMemoryGb = _customMemoryGb,
        Count = _count
    };

    private static int SeriesIndexOf(GpuCard card)
    {
        for (var i = 0; i < GpuCatalog.Series.Count; i++)
            if (string.Equals(GpuCatalog.Series[i], card.Series, StringComparison.Ordinal))
                return i;
        return CustomSeriesIndex;
    }

    private void FillCardChoices()
        => CardChoices = IsCustom ? Array.Empty<GpuCard>() : GpuCatalog.InSeries(AllSeriesChoices[_seriesIndex]);
}
