using LlamaLauncher.Mvvm;
using LlamaLauncher.Services;

namespace LlamaLauncher.ViewModels;

/// <summary>One row in Setup's Kilo permissions list: a tool and its allow/ask/deny choice.</summary>
public sealed class KiloPermissionOption : ObservableObject
{
    private string _selected = KiloPermissions.NotManaged;

    public KiloPermissionOption(KiloPermissions.Tool tool) => Tool = tool;

    public KiloPermissions.Tool Tool { get; }

    public string Key => Tool.Key;

    public string Label => Tool.Label;

    public string Hint => Tool.Hint;

    /// <summary>"(leave as is)" first, then allow, ask, deny.</summary>
    public IReadOnlyList<string> Choices { get; } =
        [KiloPermissions.NotManaged, .. KiloPermissions.Actions];

    public string Selected
    {
        get => _selected;
        set => SetProperty(ref _selected, string.IsNullOrEmpty(value) ? KiloPermissions.NotManaged : value);
    }
}
