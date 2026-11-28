using System;
using System.ComponentModel;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using LlamaLauncher.ViewModels;

namespace LlamaLauncher;

public partial class MainWindow : Window
{
    private readonly MainViewModel _viewModel = new();
    private ScrollViewer? _logScroller;

    public MainWindow()
    {
        InitializeComponent();

        _logScroller = this.FindControl<ScrollViewer>("LogScroller");
        DataContext = _viewModel;
        _viewModel.ConfirmConfigSync = ConfirmConfigSyncAsync;
        _viewModel.PropertyChanged += OnViewModelPropertyChanged;
        _viewModel.RequestShutdown = () =>
        {
            if (Application.Current?.ApplicationLifetime is
                Avalonia.Controls.ApplicationLifetimes.IClassicDesktopStyleApplicationLifetime desktop)
                desktop.Shutdown();
            else
                Close();
        };
        _viewModel.Initialize();

        // Check GitHub for a newer release once the window is up (never blocks startup).
        Opened += async (_, _) => await _viewModel.CheckForUpdatesOnStartupAsync();
    }

    /// <summary>
    /// Warns that agent config files (opencode.json and/or Claude Code's settings.json)
    /// will be rewritten, shows what changes, and returns the user's choice.
    /// </summary>
    private async Task<bool> ConfirmConfigSyncAsync(string paths, string summary)
    {
        var proceed = false;

        var message = new TextBlock
        {
            TextWrapping = TextWrapping.Wrap,
            Text = "LlamaLauncher will point your coding agents at this model. OpenCode gets " +
                   "its provider, model entry, context, active model, and agent-tool selections " +
                   "(unchecked MCP servers are disabled, not deleted). Claude Code gets the " +
                   "server URL, model name, and context window in its settings \"env\" block; " +
                   "its other settings are kept, and Restore Anthropic undoes it." +
                   Environment.NewLine + Environment.NewLine + paths
        };

        var details = new TextBlock
        {
            TextWrapping = TextWrapping.Wrap,
            FontSize = 12,
            Text = summary
        };

        var update = new Button { Content = "Update", IsDefault = true };
        var skip = new Button { Content = "Skip" };

        var dialog = new Window
        {
            Title = "Update agent configs?",
            Width = 480,
            SizeToContent = SizeToContent.Height,
            CanResize = false,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Content = new StackPanel
            {
                Margin = new Thickness(18),
                Spacing = 14,
                Children =
                {
                    message,
                    details,
                    new StackPanel
                    {
                        Orientation = Orientation.Horizontal,
                        HorizontalAlignment = HorizontalAlignment.Right,
                        Spacing = 8,
                        Children = { skip, update }
                    }
                }
            }
        };

        update.Click += (_, _) => { proceed = true; dialog.Close(); };
        skip.Click += (_, _) => { proceed = false; dialog.Close(); };

        await dialog.ShowDialog(this);
        return proceed;
    }

    /// <summary>Asks for confirmation when OpenCode YOLO-DANGEROUS is switched on; reverts it if declined.</summary>
    private async void YoloDangerous_Click(object? sender, RoutedEventArgs e)
    {
        if (sender is not CheckBox { IsChecked: true }) return;
        if (!await ConfirmYoloAsync("OpenCode", "opencode.json"))
            _viewModel.YoloDangerous = false;
    }

    /// <summary>Asks for confirmation when Claude Code YOLO-DANGEROUS is switched on; reverts it if declined.</summary>
    private async void ClaudeCodeYolo_Click(object? sender, RoutedEventArgs e)
    {
        if (sender is not CheckBox { IsChecked: true }) return;
        if (!await ConfirmYoloAsync("Claude Code", "Claude Code's settings.json"))
            _viewModel.ClaudeCodeYolo = false;
    }

    /// <summary>The shared YOLO-DANGEROUS warning. Returns true when the user enables it.</summary>
    private async Task<bool> ConfirmYoloAsync(string tool, string file)
    {
        var proceed = false;
        var allow = new Button { Content = "Enable YOLO-DANGEROUS" };
        var cancel = new Button { Content = "Cancel", IsDefault = true };

        var dialog = new Window
        {
            Title = "Enable YOLO-DANGEROUS?",
            Width = 480,
            SizeToContent = SizeToContent.Height,
            CanResize = false,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Content = new StackPanel
            {
                Margin = new Thickness(18),
                Spacing = 14,
                Children =
                {
                    new TextBlock
                    {
                        TextWrapping = TextWrapping.Wrap,
                        Text = tool + " will run every tool without asking you first: any shell " +
                               "command, edits or deletes of any file, web access, and directories " +
                               "outside the project. A local model that misreads a task can damage " +
                               "files or your system. Use it in a disposable folder or with your " +
                               "work committed to git." +
                               Environment.NewLine + Environment.NewLine +
                               "It is written to " + file + " on the next Launch or Apply."
                    },
                    new StackPanel
                    {
                        Orientation = Orientation.Horizontal,
                        HorizontalAlignment = HorizontalAlignment.Right,
                        Spacing = 8,
                        Children = { cancel, allow }
                    }
                }
            }
        };

        allow.Click += (_, _) => { proceed = true; dialog.Close(); };
        cancel.Click += (_, _) => { proceed = false; dialog.Close(); };

        await dialog.ShowDialog(this);
        return proceed;
    }

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(MainViewModel.LogText))
            Dispatcher.UIThread.Post(ScrollLogToEnd, DispatcherPriority.Background);
    }

    private void ScrollLogToEnd()
    {
        if (_logScroller is null) return;
        var maxY = Math.Max(0, _logScroller.Extent.Height - _logScroller.Viewport.Height);
        _logScroller.Offset = new Vector(_logScroller.Offset.X, maxY);
    }

    private async void BrowseOpenCode_Click(object? sender, RoutedEventArgs e)
    {
        var top = TopLevel.GetTopLevel(this);
        if (top is null) return;

        var files = await top.StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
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

    private async void BrowseClaudeCode_Click(object? sender, RoutedEventArgs e)
    {
        var top = TopLevel.GetTopLevel(this);
        if (top is null) return;

        var files = await top.StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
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

    private async void BrowseIni_Click(object? sender, RoutedEventArgs e)
    {
        var top = TopLevel.GetTopLevel(this);
        if (top is null) return;

        var file = await top.StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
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

    private async void BrowseTemplate_Click(object? sender, RoutedEventArgs e)
    {
        if (_viewModel.Editor is null) return;

        var top = TopLevel.GetTopLevel(this);
        if (top is null) return;

        var files = await top.StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = "Select a chat template (.jinja)",
            AllowMultiple = false,
            FileTypeFilter = new[]
            {
                new FilePickerFileType("Jinja template") { Patterns = new[] { "*.jinja", "*.j2", "*.txt" } },
                new FilePickerFileType("All files") { Patterns = new[] { "*" } }
            }
        });

        if (files.Count > 0 && files[0].TryGetLocalPath() is { } path && _viewModel.Editor is not null)
            _viewModel.Editor.ChatTemplateFile = path;
    }

    protected override void OnClosed(EventArgs e)
    {
        _viewModel.Shutdown();
        base.OnClosed(e);
    }
}
