using System;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;

namespace LlamaLauncher;

/// <summary>Small modal dialogs shared by the main window and the Setup window.</summary>
internal static class Dialogs
{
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
