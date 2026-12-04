using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;

namespace LlamaLauncher;

public partial class App : Application
{
    public override void Initialize() => AvaloniaXamlLoader.Load(this);

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            // Show the launch splash first; open the main window when it finishes.
            var splash = new SplashWindow();
            splash.Finished += (_, _) =>
            {
                var main = new MainWindow();
                desktop.MainWindow = main;
                main.Show();
                splash.Close();
            };
            desktop.MainWindow = splash;
        }

        base.OnFrameworkInitializationCompleted();
    }
}
