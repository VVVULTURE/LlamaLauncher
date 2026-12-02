using System;
using LlamaLauncher.Mvvm;

namespace LlamaLauncher.ViewModels;

/// <summary>One GPU check box in the tune sheet's GPUs section.</summary>
public sealed class GpuUseOption : ObservableObject
{
    private readonly Action<GpuUseOption> _toggled;

    public GpuUseOption(int index, string label, bool isChecked, Action<GpuUseOption> toggled)
    {
        Index = index;
        Label = label;
        _isChecked = isChecked;
        _toggled = toggled;
    }

    /// <summary>nvidia-smi GPU number.</summary>
    public int Index { get; }

    /// <summary>"GPU 0 · RTX 5060 Ti · 16 GB".</summary>
    public string Label { get; }

    private bool _isChecked;
    public bool IsChecked
    {
        get => _isChecked;
        set
        {
            if (SetProperty(ref _isChecked, value)) _toggled(this);
        }
    }

    /// <summary>Changes the box without telling the profile (used when syncing from it).</summary>
    public void SetCheckedSilently(bool value)
    {
        if (_isChecked == value) return;
        _isChecked = value;
        OnPropertyChanged(nameof(IsChecked));
    }
}
