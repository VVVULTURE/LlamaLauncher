using System;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;

namespace LlamaLauncher;

/// <summary>What to do with unsaved profile edits when the window closes.</summary>
internal enum UnsavedEditsChoice
{
    Cancel,
    Save,
    Discard
}

/// <summary>Small modal dialogs shared by the main window and the Setup window.</summary>
internal static class Dialogs
{
    /// <summary>A yes/no question over <paramref name="owner"/>; true when the user picks <paramref name="okText"/>.</summary>
    public static async Task<bool> ConfirmAsync(Window owner, string title, string message, string okText)
    {
        var proceed = false;
        var ok = new Button { Content = okText };
        var cancel = new Button { Content = "Cancel", IsDefault = true };

        var dialog = new Window
        {
            Title = title,
            Width = 460,
            SizeToContent = SizeToContent.Height,
            CanResize = false,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Content = new StackPanel
            {
                Margin = new Thickness(18),
                Spacing = 14,
                Children =
                {
                    new TextBlock { TextWrapping = TextWrapping.Wrap, Text = message },
                    new StackPanel
                    {
                        Orientation = Orientation.Horizontal,
                        HorizontalAlignment = HorizontalAlignment.Right,
                        Spacing = 8,
                        Children = { cancel, ok }
                    }
                }
            }
        };

        ok.Click += (_, _) => { proceed = true; dialog.Close(); };
        cancel.Click += (_, _) => { proceed = false; dialog.Close(); };

        await dialog.ShowDialog(owner);
        return proceed;
    }

    /// <summary>Asks whether to save, discard or keep editing the profiles named in <paramref name="profiles"/>.</summary>
    public static async Task<UnsavedEditsChoice> AskUnsavedEditsAsync(Window owner, string profiles)
    {
        var choice = UnsavedEditsChoice.Cancel;
        var save = new Button { Content = "Save and close", IsDefault = true };
        var discard = new Button { Content = "Discard and close" };
        var cancel = new Button { Content = "Cancel" };

        var dialog = new Window
        {
            Title = "Unsaved profile changes",
            Width = 460,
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
                        Text = "These profiles have changes that haven't been saved:" +
                               Environment.NewLine + Environment.NewLine + profiles
                    },
                    new StackPanel
                    {
                        Orientation = Orientation.Horizontal,
                        HorizontalAlignment = HorizontalAlignment.Right,
                        Spacing = 8,
                        Children = { cancel, discard, save }
                    }
                }
            }
        };

        save.Click += (_, _) => { choice = UnsavedEditsChoice.Save; dialog.Close(); };
        discard.Click += (_, _) => { choice = UnsavedEditsChoice.Discard; dialog.Close(); };
        cancel.Click += (_, _) => { choice = UnsavedEditsChoice.Cancel; dialog.Close(); };

        await dialog.ShowDialog(owner);
        return choice;
    }

    /// <summary>
    /// The shared YOLO-DANGEROUS warning, shown over <paramref name="owner"/>.
    /// Returns true when the user enables it.
    /// </summary>
    public static async Task<bool> ConfirmYoloAsync(Window owner, string tool, string file)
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

        await dialog.ShowDialog(owner);
        return proceed;
    }
}
