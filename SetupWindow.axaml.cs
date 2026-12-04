using System;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using LlamaLauncher.ViewModels;

namespace LlamaLauncher;

/// <summary>
/// The gear "Setup" screen: paths for llama-server, the models folder, config.ini,
/// opencode.json and Claude Code, the live-gauge options, and updates. It edits the same
/// <see cref="MainViewModel"/> as the main window and saves when it closes.
/// </summary>
public partial class SetupWindow : Window
{
    private readonly MainViewModel? _viewModel;

    /// <summary>Required by the XAML loader and designer. Use the view-model overload at runtime.</summary>
    public SetupWindow()
    {
        InitializeComponent();
    }

    public SetupWindow(MainViewModel viewModel) : this()
    {
        _viewModel = viewModel;
        DataContext = viewModel;
        viewModel.RefreshPushHookStatus(); // an agent may have been edited since Setup was last open
    }

    private void Close_Click(object? sender, RoutedEventArgs e) => Close();

    protected override void OnClosed(EventArgs e)
    {
        _viewModel?.SaveSetup();
        base.OnClosed(e);
    }

    /// <summary>Asks for confirmation when Claude Code YOLO-DANGEROUS is switched on; reverts it if declined.</summary>
    private async void ClaudeCodeYolo_Click(object? sender, RoutedEventArgs e)
    {
        if (_viewModel is null || sender is not ToggleButton { IsChecked: true }) return;
        if (!await Dialogs.ConfirmYoloAsync(this, "Claude Code", "Claude Code's settings.json"))
            _viewModel.ClaudeCodeYolo = false;
    }

    /// <summary>Asks for confirmation when OpenCode YOLO-DANGEROUS is switched on; reverts it if declined.</summary>
    private async void OpenCodeYolo_Click(object? sender, RoutedEventArgs e)
    {
        if (_viewModel is null || sender is not ToggleButton { IsChecked: true }) return;
        if (!await Dialogs.ConfirmYoloAsync(this, "OpenCode", "opencode.json"))
            _viewModel.YoloDangerous = false;
    }

    private async void BrowseServer_Click(object? sender, RoutedEventArgs e)
    {
        try
        {
            if (_viewModel is null) return;

            var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
            {
                Title = "Select llama-server",
                AllowMultiple = false,
                FileTypeFilter = new[]
                {
                    new FilePickerFileType("llama-server") { Patterns = new[] { "llama-server*", "*.exe" } },
                    new FilePickerFileType("All files") { Patterns = new[] { "*" } }
                }
            });

            if (files.Count > 0 && files[0].TryGetLocalPath() is { } path)
                _viewModel.ServerPath = path;
        }
        catch (Exception ex)
        {
            _viewModel?.ReportUiError("Choosing llama-server", ex);
        }
    }

    private async void BrowseModels_Click(object? sender, RoutedEventArgs e)
    {
        try
        {
            if (_viewModel is null) return;

            var folders = await StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions
            {
                Title = "Select the models folder (.gguf files)",
                AllowMultiple = false
            });

            if (folders.Count > 0 && folders[0].TryGetLocalPath() is { } path)
                _viewModel.ModelsFolder = path;
        }
        catch (Exception ex)
        {
            _viewModel?.ReportUiError("Choosing the models folder", ex);
        }
    }

    private async void BrowseIni_Click(object? sender, RoutedEventArgs e)
    {
        try
        {
            if (_viewModel is null) return;

            var file = await StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
            {
                Title = "Choose where to write the llama-server config.ini",
                SuggestedFileName = "config.ini",
                DefaultExtension = "ini",
                ShowOverwritePrompt = false,
                FileTypeChoices = new[]
                {
                    new FilePickerFileType("INI preset") { Patterns = new[] { "*.ini" } },
                    new FilePickerFileType("All files") { Patterns = new[] { "*" } }
                }
            });

            if (file?.TryGetLocalPath() is { } path)
                _viewModel.PresetIniPath = path;
        }
        catch (Exception ex)
        {
            _viewModel?.ReportUiError("Choosing the config.ini path", ex);
        }
    }

    private async void BrowseOpenCode_Click(object? sender, RoutedEventArgs e)
    {
        try
        {
            if (_viewModel is null) return;

            var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
            {
                Title = "Select opencode.json",
                AllowMultiple = false,
                FileTypeFilter = new[]
                {
                    new FilePickerFileType("OpenCode config") { Patterns = new[] { "*.json" } },
                    new FilePickerFileType("All files") { Patterns = new[] { "*" } }
                }
            });

            if (files.Count > 0 && files[0].TryGetLocalPath() is { } path)
                _viewModel.OpenCodePath = path;
        }
        catch (Exception ex)
        {
            _viewModel?.ReportUiError("Choosing opencode.json", ex);
        }
    }

    private async void BrowseClaudeCode_Click(object? sender, RoutedEventArgs e)
    {
        try
        {
            if (_viewModel is null) return;

            var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
            {
                Title = "Select Claude Code settings.json",
                AllowMultiple = false,
                FileTypeFilter = new[]
                {
                    new FilePickerFileType("Claude Code settings") { Patterns = new[] { "*.json" } },
                    new FilePickerFileType("All files") { Patterns = new[] { "*" } }
                }
            });

            if (files.Count > 0 && files[0].TryGetLocalPath() is { } path)
                _viewModel.ClaudeCodePath = path;
        }
        catch (Exception ex)
        {
            _viewModel?.ReportUiError("Choosing Claude Code settings", ex);
        }
    }

    private async void BrowseKilo_Click(object? sender, RoutedEventArgs e)
    {
        try
        {
            if (_viewModel is null) return;

            var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
            {
                Title = "Select kilo.json or kilo.jsonc",
                AllowMultiple = false,
                FileTypeFilter = new[]
                {
                    new FilePickerFileType("Kilo config") { Patterns = new[] { "*.json", "*.jsonc" } },
                    new FilePickerFileType("All files") { Patterns = new[] { "*" } }
                }
            });

            if (files.Count > 0 && files[0].TryGetLocalPath() is { } path)
                _viewModel.KiloPath = path;
        }
        catch (Exception ex)
        {
            _viewModel?.ReportUiError("Choosing the Kilo config", ex);
        }
    }

    /// <summary>Asks for confirmation when Kilo YOLO-DANGEROUS is switched on; reverts it if declined.</summary>
    private async void KiloYolo_Click(object? sender, RoutedEventArgs e)
    {
        if (_viewModel is null || sender is not ToggleButton { IsChecked: true }) return;
        if (!await Dialogs.ConfirmYoloAsync(this, "Kilo", "the Kilo config"))
            _viewModel.KiloYolo = false;
    }
}
