using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Linq;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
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
    private Button? _copyLogButton;
    private Button? _copyCommandButton;
    private SetupWindow? _setupWindow;
    private bool _closeConfirmed;
    private bool _closePromptOpen;

    public MainWindow()
    {
        InitializeComponent();

        _logScroller = this.FindControl<ScrollViewer>("LogScroller");
        _copyLogButton = this.FindControl<Button>("CopyLogButton");
        _copyCommandButton = this.FindControl<Button>("CopyCommandButton");
        DataContext = _viewModel;
        _viewModel.ConfirmConfigSync = ConfirmConfigSyncAsync;
        _viewModel.ChooseAgentSyncs = ChooseAgentSyncsAsync;
        _viewModel.ConfirmAction = (title, message, okText) =>
            Dialogs.ConfirmAsync(_setupWindow ?? (Window)this, title, message, okText);
        _viewModel.PropertyChanged += OnViewModelPropertyChanged;
        _viewModel.RequestShutdown = () =>
        {
            // Shutting down to install an update: don't hold it up with the unsaved-edits prompt.
            _closeConfirmed = true;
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
                   "its other settings are kept, and Restore Anthropic undoes it. Kilo gets its " +
                   "provider, model entry, context, active model (for its agents too), MCP servers and tool " +
                   "permissions; your original Kilo file is copied to a .llamalauncher.bak file first." +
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

        // While Setup is open (e.g. its Claude Code "Apply"), show this over Setup, not behind it.
        await dialog.ShowDialog(_setupWindow ?? (Window)this);
        return proceed;
    }

    /// <summary>What each agent's sync rewrites, shown under its tick box when a model loads.</summary>
    private static string DescribeAgentWrite(AgentClient client) => client switch
    {
        AgentClient.OpenCode =>
            "Writes the provider, model entry, context, active model and agent-tool selections " +
            "(unticked MCP servers are disabled, not deleted).",
        AgentClient.ClaudeCode =>
            "Writes the server URL, model name and context window to the settings \"env\" block; " +
            "other settings are kept, and Restore Anthropic settings undoes it.",
        AgentClient.Kilo =>
            "Writes the provider, model entry, context and active model (also for Kilo's code, plan, ask, " +
            "debug and orchestrator agents, unless you gave one another model), MCP servers and tool " +
            "permissions; the original file is copied to a .llamalauncher.bak file first.",
        _ => string.Empty
    };

    /// <summary>
    /// Shown after a model loads: one tick box per coding agent that is about to be pointed at it,
    /// all ticked. Returns the agents still ticked when the user presses Update; Skip all (or
    /// closing the dialog) returns none, so no agent config is changed.
    /// </summary>
    private async Task<IReadOnlyCollection<AgentClient>> ChooseAgentSyncsAsync(IReadOnlyList<AgentSyncTarget> targets)
    {
        var chosen = new List<AgentClient>();
        var boxes = new List<(AgentSyncTarget Target, CheckBox Box)>();

        var update = new Button { Content = "Update selected", IsDefault = true };
        var skip = new Button { Content = "Skip all" };

        var list = new StackPanel { Spacing = 12 };
        foreach (var target in targets)
        {
            var box = new CheckBox
            {
                IsChecked = true,
                Content = new TextBlock { Text = target.Name, FontWeight = Avalonia.Media.FontWeight.SemiBold }
            };
            box.Click += (_, _) => update.IsEnabled = boxes.Any(b => b.Box.IsChecked == true);
            boxes.Add((target, box));

            var detail = new StackPanel
            {
                Margin = new Thickness(28, 2, 0, 0),
                Spacing = 4,
                Children =
                {
                    new TextBlock
                    {
                        Text = target.Path,
                        TextWrapping = TextWrapping.Wrap,
                        FontSize = 11.5,
                        FontFamily = this.TryFindResource("MonoFont", out var mono) && mono is Avalonia.Media.FontFamily family
                            ? family
                            : Avalonia.Media.FontFamily.Default
                    },
                    new TextBlock { Text = DescribeAgentWrite(target.Client), TextWrapping = TextWrapping.Wrap, FontSize = 12 },
                    new TextBlock { Text = target.Summary, TextWrapping = TextWrapping.Wrap, FontSize = 12, Opacity = 0.8 }
                }
            };

            list.Children.Add(new StackPanel { Children = { box, detail } });
        }

        var dialog = new Window
        {
            Title = "Update coding agents?",
            Width = 540,
            SizeToContent = SizeToContent.Height,
            MaxHeight = 760,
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
                        Text = "The model is loaded. Tick the coding agents to point at it. " +
                               "Unticked agents are skipped for this load and their files are not changed."
                    },
                    new ScrollViewer
                    {
                        MaxHeight = 560,
                        VerticalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Auto,
                        Content = list
                    },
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

        update.Click += (_, _) =>
        {
            chosen.AddRange(boxes.Where(b => b.Box.IsChecked == true).Select(b => b.Target.Client));
            dialog.Close();
        };
        skip.Click += (_, _) => dialog.Close();

        await dialog.ShowDialog(_setupWindow ?? (Window)this);
        return chosen;
    }

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(MainViewModel.LogText) or nameof(MainViewModel.IsLogExpanded))
            Dispatcher.UIThread.Post(ScrollLogToEnd, DispatcherPriority.Background);
    }

    /// <summary>Clicking the dimmed area beside the tune sheet closes it (edits stay until saved or cancelled).</summary>
    private void Scrim_PointerPressed(object? sender, PointerPressedEventArgs e)
        => _viewModel.IsTuneSheetOpen = false;

    protected override void OnKeyDown(KeyEventArgs e)
    {
        if (e.Key == Key.Escape && _viewModel.IsTuneSheetOpen)
        {
            _viewModel.IsTuneSheetOpen = false;
            e.Handled = true;
            return;
        }
        base.OnKeyDown(e);
    }

    /// <summary>Copies the tune sheet's llama-server command line.</summary>
    private async void CopyCommand_Click(object? sender, RoutedEventArgs e)
    {
        try
        {
            var clipboard = TopLevel.GetTopLevel(this)?.Clipboard;
            if (clipboard is null || string.IsNullOrEmpty(_viewModel.CommandPreview)) return;

            await clipboard.SetTextAsync(_viewModel.CommandPreview);
            if (_copyCommandButton is null) return;
            _copyCommandButton.Content = "Copied";
            await Task.Delay(1500);
            _copyCommandButton.Content = "Copy command";
        }
        catch (Exception ex)
        {
            _viewModel.ReportUiError("Copy command", ex);
        }
    }

    private void ScrollLogToEnd()
    {
        if (_logScroller is null) return;
        var maxY = Math.Max(0, _logScroller.Extent.Height - _logScroller.Viewport.Height);
        _logScroller.Offset = new Vector(_logScroller.Offset.X, maxY);
    }

    /// <summary>Opens the gear Setup window (paths, Claude Code, updates). Saves when it closes.</summary>
    private async void Setup_Click(object? sender, RoutedEventArgs e)
    {
        if (_setupWindow is not null)
        {
            _setupWindow.Activate();
            return;
        }

        _setupWindow = new SetupWindow(_viewModel);
        try
        {
            await _setupWindow.ShowDialog(this);
        }
        finally
        {
            _setupWindow = null;
        }
    }

    /// <summary>Copies the whole server output panel to the clipboard.</summary>
    private async void CopyLog_Click(object? sender, RoutedEventArgs e)
    {
        try
        {
            var clipboard = TopLevel.GetTopLevel(this)?.Clipboard;
            if (clipboard is null) return;

            await clipboard.SetTextAsync(_viewModel.LogText);

            // Brief confirmation on the button itself, then back to "Copy".
            if (_copyLogButton is null) return;
            _copyLogButton.Content = "Copied";
            await Task.Delay(1500);
            _copyLogButton.Content = "Copy log";
        }
        catch (Exception ex)
        {
            _viewModel.ReportUiError("Copy log", ex);
        }
    }

    private async void BrowseTemplate_Click(object? sender, RoutedEventArgs e)
    {
        try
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
        catch (Exception ex)
        {
            _viewModel.ReportUiError("Choosing a chat template", ex);
        }
    }

    /// <summary>
    /// Closing with unsaved profile edits asks first (Save / Discard / Cancel) instead of
    /// silently dropping them. The close is cancelled while the question is open and repeated
    /// once it has been answered.
    /// </summary>
    protected override void OnClosing(WindowClosingEventArgs e)
    {
        if (!_closeConfirmed && _viewModel.HasUnsavedEdits)
        {
            e.Cancel = true;
            if (!_closePromptOpen) _ = ConfirmCloseAsync();
        }
        base.OnClosing(e);
    }

    private async Task ConfirmCloseAsync()
    {
        _closePromptOpen = true;
        try
        {
            var names = string.Join(Environment.NewLine, _viewModel.UnsavedProfileNames);
            var choice = await Dialogs.AskUnsavedEditsAsync(this, names);
            if (choice == UnsavedEditsChoice.Cancel) return;
            if (choice == UnsavedEditsChoice.Save && !_viewModel.SaveAllUnsavedEdits())
            {
                // Nothing was written: don't close as if it had been.
                var closeAnyway = await Dialogs.ConfirmAsync(this, "Changes not saved",
                    (_viewModel.ConfigSaveError ?? "The settings file couldn't be written.") + Environment.NewLine + Environment.NewLine +
                    "Close anyway and lose these changes? Choose Cancel to keep LlamaLauncher open and try again.",
                    "Close anyway");
                if (!closeAnyway) return;
            }
        }
        catch (Exception ex)
        {
            // Saving threw: keep the window open so the edits aren't lost; the log says why.
            _viewModel.ReportUiError("Saving changes on close", ex);
            return;
        }
        finally
        {
            _closePromptOpen = false;
        }

        _closeConfirmed = true;
        Close();
    }

    protected override void OnClosed(EventArgs e)
    {
        _viewModel.Shutdown();
        base.OnClosed(e);
    }
}
