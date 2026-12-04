using LlamaLauncher.Controls;
using Avalonia.Media.Imaging;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.VisualTree;
using LlamaLauncher.Services;
using LlamaLauncher.ViewModels;
using Xunit;
using Xunit.Abstractions;

[assembly: AvaloniaTestApplication(typeof(LlamaLauncher.Tests.TestAppBuilder))]

namespace LlamaLauncher.Tests;

public static class TestAppBuilder
{
    public static AppBuilder BuildAvaloniaApp() => AppBuilder.Configure<App>()
        .WithInterFont()
        .UseSkia()
        .UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false });
}

/// <summary>
/// Renders the real windows headlessly. This proves the XAML (including the new Kilo cards) loads,
/// binds, and draws; it is not a substitute for looking at the app on screen.
/// </summary>
public class UiSmokeTests(ITestOutputHelper output)
{
    public static string ShotDir => Path.Combine(AppContext.BaseDirectory, "screenshots");

    private static IEnumerable<T> All<T>(Control root) where T : Control
        => root.GetVisualDescendants().OfType<T>();

    private static double kiloHeaderTop(ScrollViewer scroller, Control header)
        => header.TranslatePoint(new Point(0, 0), (Visual)scroller.Content!)?.Y ?? 0;

    [AvaloniaFact]
    public void SetupWindow_ShowsKiloCard_WithOneRowPerPermission_AndRenders()
    {
        var vm = new MainViewModel { UseKilo = true, KiloPath = Path.Combine(Path.GetTempPath(), "kilo-ui-smoke", "kilo.json") };
        var win = new SetupWindow(vm) { Width = 1000, Height = 1200 };
        win.Show();

        var texts = All<TextBlock>(win).Select(t => t.Text ?? "").ToList();
        Assert.Contains(texts, t => t.Contains("Kilo", StringComparison.OrdinalIgnoreCase));

        var combos = All<ComboBox>(win).Where(c => c.ItemsSource is IEnumerable<string> s && s.Contains(KiloPermissions.NotManaged)).ToList();
        Assert.Equal(KiloPermissions.Tools.Count, combos.Count);
        Assert.All(combos, c => Assert.Equal(KiloPermissions.NotManaged, c.SelectedItem));

        Assert.DoesNotContain(vm.KiloPermissionOptions, o => o.Key == "write");   // see KiloPermissions.Tools comment

        Directory.CreateDirectory(ShotDir);
        var frame = win.CaptureRenderedFrame();
        Assert.NotNull(frame);
        var path = Path.Combine(ShotDir, "setup.png");
        frame!.Save(path);
        output.WriteLine("screenshot: " + path);

        // The window is taller than the headless screen: scroll to the bottom, where the Kilo card is.
        var scroller = All<ScrollViewer>(win).OrderByDescending(v => v.Extent.Height).First();
        var kiloTop = kiloHeaderTop(scroller, All<TextBlock>(win).Last(t => t.Text == "Kilo"));   // the card header, not the Coding agents picker
        scroller.Offset = new Vector(0, Math.Max(0, kiloTop - 8));
        Avalonia.Threading.Dispatcher.UIThread.RunJobs();
        var kiloShot = Path.Combine(ShotDir, "setup-kilo.png");
        win.CaptureRenderedFrame()!.Save(kiloShot);
        output.WriteLine($"screenshot: {kiloShot} (scroll extent {scroller.Extent.Height}, viewport {scroller.Viewport.Height})");
        win.Close();
    }

    [AvaloniaFact]
    public void ChoosingAPermission_FlowsToTheViewModel()
    {
        var vm = new MainViewModel { UseKilo = true };
        var win = new SetupWindow(vm) { Width = 1000, Height = 1200 };
        win.Show();
        var combo = All<ComboBox>(win).First(c => c.ItemsSource is IEnumerable<string> s && s.Contains(KiloPermissions.NotManaged));
        combo.SelectedItem = "deny";
        Assert.Contains(vm.KiloPermissionOptions, o => o.Selected == "deny");
        win.Close();
    }

    [AvaloniaFact]
    public void GitHubCard_ExplainsTheSteps_AndTheAddButtonNeedsATokenAndATool()
    {
        var vm = new MainViewModel { UseKilo = true };
        var win = new SetupWindow(vm) { Width = 1000, Height = 1200 };
        win.Show();

        var texts = All<TextBlock>(win).Select(t => t.Text ?? "").ToList();
        Assert.Contains(texts, t => t == "Add GitHub authentication");
        Assert.Contains(texts, t => t.StartsWith("Recommended: a fine-grained token", StringComparison.Ordinal));
        Assert.Contains(texts, t => t.Contains("repo scope", StringComparison.Ordinal));
        Assert.Contains(texts, t => t.StartsWith("3. Choose where", StringComparison.Ordinal));
        Assert.Contains(texts, t => t == "Read-only GitHub access");
        Assert.True(vm.GitHubReadOnly);                                           // on by default

        Assert.False(vm.AddGitHubAuthCommand.CanExecute(null));                  // no token, no tool
        vm.GitHubToken = "ghp_" + new string('a', 36);
        Assert.False(vm.AddGitHubAuthCommand.CanExecute(null));                  // token but no tool
        vm.GitHubKilo = true;
        Assert.True(vm.AddGitHubAuthCommand.CanExecute(null));
        Assert.True(vm.CheckGitHubTokenCommand.CanExecute(null));

        var tokenBox = All<TextBox>(win).First(b => b.PasswordChar == '●');
        Assert.Equal(vm.GitHubToken, tokenBox.Text);                              // bound, and masked on screen

        var scroller = All<ScrollViewer>(win).OrderByDescending(v => v.Extent.Height).First();
        var header = All<TextBlock>(win).First(t => t.Text == "Add GitHub authentication");
        for (var pass = 0; pass < 3; pass++)                                      // layout settles over a few passes
        {
            Avalonia.Threading.Dispatcher.UIThread.RunJobs();
            var y = header.TranslatePoint(new Point(0, 0), (Visual)scroller.Content!)?.Y ?? 0;
            scroller.Offset = new Vector(0, Math.Max(0, y - 8));
        }
        Avalonia.Threading.Dispatcher.UIThread.RunJobs();
        Directory.CreateDirectory(ShotDir);
        var shot = Path.Combine(ShotDir, "setup-github.png");
        win.CaptureRenderedFrame()!.Save(shot);
        output.WriteLine("screenshot: " + shot);
        win.Close();
    }

    [AvaloniaFact]
    public async Task AddingGitHubAuth_FromTheCard_WritesTheReference_ClearsTheToken_AndReportsEachTool()
    {
        const string token = "ghp_" + "UITESTUITESTUITESTUITESTUITESTUITEST1";
        using var t = new TempDir();
        using var api = new FakeGitHubApi(_ => (200, """{"login":"octo"}""", "repo"));
        var env = new FakeUserEnvironment();
        var vm = new MainViewModel
        {
            UseKilo = true, UseOpenCode = true, UseClaudeCode = true,
            KiloPath = t.File("kilo.json"), OpenCodePath = t.File("opencode.json")
        };
        vm.UseGitHubService(new GitHubAuthService(env, new KiloSyncService(new FakeKiloCli(true, "")),
                                                  new OpenCodeSyncService(), new FakeClaudeCli(), new HttpClient(), api.Url));
        vm.GitHubToken = token;
        vm.GitHubKilo = true; vm.GitHubOpenCode = true; vm.GitHubClaude = true;

        vm.AddGitHubAuthCommand.Execute(null);
        for (var i = 0; i < 100 && (vm.GitHubBusy || vm.GitHubResult is "" or "Working…"); i++)
        {
            Avalonia.Threading.Dispatcher.UIThread.RunJobs();
            await Task.Delay(50);
        }

        Assert.Equal(string.Empty, vm.GitHubToken);                               // cleared after success
        Assert.Equal(token, env.Values["GITHUB_PERSONAL_ACCESS_TOKEN"]);
        Assert.Contains("Kilo:", vm.GitHubResult);
        Assert.Contains("OpenCode:", vm.GitHubResult);
        Assert.Contains("Claude Code:", vm.GitHubResult);
        Assert.DoesNotContain(token, vm.GitHubResult);
        Assert.DoesNotContain(token, vm.LogText);                                 // and never in the app log
        Assert.DoesNotContain(token, File.ReadAllText(t.File("kilo.json")));
    }

    // Lives here rather than in ReviewFixTests: every [AvaloniaFact] must share this class so the
    // headless UI thread is never driven by two test classes at once (xUnit runs classes in parallel).
    [AvaloniaFact]
    public async Task AddingGitHubAuth_TicksGitHub_SoTheNextKiloSyncKeepsItEnabled()
    {
        using var t = new TempDir();
        using var api = new FakeGitHubApi(_ => (200, """{"login":"octo"}""", "repo"));
        var kilo = t.File("kilo.json");
        var vm = ReviewFixTests.VmWithCatalog(kiloPath: kilo);
        vm.UseGitHubService(new GitHubAuthService(new FakeUserEnvironment(), new KiloSyncService(null),
                                                  new OpenCodeSyncService(), new FakeClaudeCli(), new HttpClient(), api.Url));
        vm.GitHubToken = ReviewFixTests.Token;
        vm.GitHubKilo = true;

        vm.AddGitHubAuthCommand.Execute(null);
        for (var i = 0; i < 100 && (vm.GitHubBusy || vm.GitHubResult is "" or "Working…"); i++)
        {
            Avalonia.Threading.Dispatcher.UIThread.RunJobs();
            await Task.Delay(50);
        }

        Assert.True(vm.McpServers.Single(o => o.Id == "github").IsEnabled, vm.GitHubResult);
        Assert.Contains("Agent tools: GitHub is now ticked", vm.GitHubResult);
        Assert.True(ReviewFixTests.GitHubEntry(kilo)!["enabled"]!.GetValue<bool>());

        // What a model load (or "Apply tools to Kilo now") writes next.
        var r = new KiloSyncService(null).ApplyFeatures(kilo, ReviewFixTests.FeaturesFrom(vm));
        Assert.True(r.Ok, r.Message);
        Assert.True(ReviewFixTests.GitHubEntry(kilo)!["enabled"]!.GetValue<bool>());
    }

    // ---- Coding agents (from AgentSelectionTests; [AvaloniaFact] tests must share this class) ----

    // ---- Load ---------------------------------------------------------------------------

    [AvaloniaFact]   // logging posts to the UI dispatcher
    public async Task Load_ListsOnlyPickedAgents_AndSkipsTheOnesUnticked()
    {
        using var t = new TempDir();
        var openCode = t.File("opencode.json");
        var kilo = t.File("kilo.json");
        var claude = t.File("settings.json");
        IReadOnlyList<AgentSyncTarget>? offered = null;

        var vm = new MainViewModel
        {
            UseOpenCode = true, OpenCodePath = openCode,
            UseKilo = true, KiloPath = kilo,
            UseClaudeCode = false, ClaudeCodePath = claude,           // has a path but is not picked
            ChooseAgentSyncs = targets =>
            {
                offered = targets;
                return Task.FromResult<IReadOnlyCollection<AgentClient>>(new[] { AgentClient.OpenCode });   // untick Kilo
            }
        };

        await vm.SyncAgentsAfterLoadAsync(AgentSelectionTests.Profile(), isServing: () => true);

        Assert.NotNull(offered);
        Assert.Equal(new[] { AgentClient.OpenCode, AgentClient.Kilo }, offered!.Select(o => o.Client));
        Assert.True(File.Exists(openCode));
        Assert.Contains("test-model", File.ReadAllText(openCode));
        Assert.False(File.Exists(kilo));
        Assert.False(File.Exists(claude));
        Assert.Equal("Skipped for this load", vm.KiloStatus);
    }

    [AvaloniaFact]   // logging posts to the UI dispatcher
    public async Task Load_SkipAll_ChangesNoFile()
    {
        using var t = new TempDir();
        var openCode = t.File("opencode.json");
        var vm = new MainViewModel
        {
            UseOpenCode = true, OpenCodePath = openCode,
            ChooseAgentSyncs = _ => Task.FromResult<IReadOnlyCollection<AgentClient>>(new List<AgentClient>())
        };

        await vm.SyncAgentsAfterLoadAsync(AgentSelectionTests.Profile(), isServing: () => true);

        Assert.False(File.Exists(openCode));
        Assert.Equal("Skipped for this load", vm.OpenCodeStatus);
    }

    [AvaloniaFact]   // logging posts to the UI dispatcher
    public async Task Load_WithNoAgentPicked_AsksNothing()
    {
        var asked = false;
        var vm = new MainViewModel
        {
            OpenCodePath = "o.json", KiloPath = "k.json", ClaudeCodePath = "s.json",
            ChooseAgentSyncs = _ =>
            {
                asked = true;
                return Task.FromResult<IReadOnlyCollection<AgentClient>>(new List<AgentClient>());
            }
        };

        await vm.SyncAgentsAfterLoadAsync(AgentSelectionTests.Profile(), isServing: () => true);

        Assert.False(asked);
    }

    // ---- Setup window -------------------------------------------------------------------

    [AvaloniaFact]
    public void Setup_ShowsAPathBoxOnlyForPickedAgents()
    {
        var vm = new MainViewModel { UseClaudeCode = true };
        var win = new SetupWindow(vm) { Width = 1000, Height = 1200 };
        win.Show();
        Avalonia.Threading.Dispatcher.UIThread.RunJobs();

        // OpenCode, Claude Code and Kilo each have one path box with this watermark.
        var pathBoxes = win.GetVisualDescendants().OfType<TextBox>().Where(b => b.Watermark is "Blank: off").ToList();
        Assert.Equal(3, pathBoxes.Count);
        Assert.Single(pathBoxes, b => b.IsEffectivelyVisible);

        vm.UseKilo = true;
        Avalonia.Threading.Dispatcher.UIThread.RunJobs();
        Assert.Equal(2, pathBoxes.Count(b => b.IsEffectivelyVisible));

        win.Close();
    }

    [AvaloniaFact]
    public void PushCard_AsksForTheKeysOnlyWhenSwitchedOn_AndRenders()
    {
        var vm = new MainViewModel { UseClaudeCode = true, ClaudeCodePath = Path.Combine(Path.GetTempPath(), "push-ui-smoke", "settings.json") };
        var win = new SetupWindow(vm) { Width = 1000, Height = 1200 };
        win.Show();

        Assert.Contains(All<TextBlock>(win), t => t.Text == "Push notifications");
        TextBox[] KeyBoxes() => All<TextBox>(win).Where(b => b.Watermark is "30 letters and digits").ToArray();
        Assert.Equal(2, KeyBoxes().Length);
        Assert.All(KeyBoxes(), b => Assert.False(b.IsEffectivelyVisible));          // switched off: no keys asked for
        Assert.False(vm.SendTestPushCommand.CanExecute(null));

        vm.PushEnabled = true;
        Avalonia.Threading.Dispatcher.UIThread.RunJobs();
        Assert.All(KeyBoxes(), b => Assert.True(b.IsEffectivelyVisible));
        Assert.True(vm.SendTestPushCommand.CanExecute(null));
        Assert.True(vm.InstallPushHooksCommand.CanExecute(null));                  // Claude Code picked with a path
        Assert.Contains("Claude Code: hooks not installed", vm.PushHookStatus);

        vm.PushUserKey = "short";
        Assert.Contains("30 letters and digits", vm.PushKeyProblem);

        Directory.CreateDirectory(ShotDir);
        var scroller = All<ScrollViewer>(win).OrderByDescending(v => v.Extent.Height).First();
        var header = All<TextBlock>(win).First(t => t.Text == "Push notifications");
        scroller.Offset = new Vector(0, Math.Max(0, kiloHeaderTop(scroller, header) - 8));
        Avalonia.Threading.Dispatcher.UIThread.RunJobs();
        var shot = Path.Combine(ShotDir, "setup-push.png");
        win.CaptureRenderedFrame()!.Save(shot);
        output.WriteLine("screenshot: " + shot);
        win.Close();
    }

    // ---- Agent tools: Claude Code button ----

    [AvaloniaFact]
    public async Task Button_IsShown_AndAppliesTheTickedServers()
    {
        var win = new LlamaLauncher.MainWindow();
        var vm = (LlamaLauncher.ViewModels.MainViewModel)win.DataContext!;
        vm.ConfirmConfigSync = null;                       // no dialog in a test
        var cli = new FakeClaudeToolsCli();
        vm.UseClaudeCliForTools(cli);
        foreach (var o in vm.McpServers) o.IsEnabled = o.Id is "playwright" or "context7";
        win.Show();
        var button = Avalonia.VisualTree.VisualExtensions.GetVisualDescendants(win)
            .OfType<Avalonia.Controls.Button>()
            .Single(b => b.Content as string == "Apply tools to Claude Code now");
        Assert.True(button.IsVisible);
        Assert.True(button.IsEffectivelyEnabled);

        await vm.ApplyClaudeToolsAsync();
        Assert.Equal(["add context7", "add playwright"], cli.Calls.OrderBy(c => c));
        Assert.Contains("Claude Code: MCP (user scope): 2 added", vm.LogText);
        win.Close();
    }

    // ---- Gauge rendering: same pixels, cost per frame ----
    // Set GAUGE_FRAMES_DIR to save reference frames before and after a change to Gauge.Render and
    // compare the folders file by file (identical PNGs = identical pixels).
    [AvaloniaFact]
    public void Gauge_RendersSamePixels_AndReportsCost()
    {
        var gauge = new Gauge { Width = 388, Height = 388, Radius = 150, Maximum = 120, MinorStep = 5, LabelStep = 20, Ghost = 40 };
        gauge.Measure(new Size(388, 388));
        gauge.Arrange(new Rect(0, 0, 388, 388));
        using var bmp = new RenderTargetBitmap(new PixelSize(388, 388));

        // Set GAUGE_FRAMES_DIR to save reference frames, e.g. before and after a change to Gauge.Render,
        // then compare the two folders file by file: identical PNGs mean identical pixels.
        var framesRoot = Environment.GetEnvironmentVariable("GAUGE_FRAMES_DIR");
        foreach (var v in new[] { 0.0, 33.3, 87.5, 120.0 })
        {
            gauge.Value = v;
            bmp.Render(gauge);
            if (framesRoot is null) continue;
            var dir = Path.Combine(framesRoot, "gauge-frames");
            Directory.CreateDirectory(dir);
            bmp.Save(Path.Combine(dir, $"v{v:0.0}.png"));
        }

        for (var i = 0; i < 50; i++) { gauge.Value = i; bmp.Render(gauge); }   // warm up
        GC.Collect();
        var bytes = GC.GetAllocatedBytesForCurrentThread();
        var sw = System.Diagnostics.Stopwatch.StartNew();
        const int n = 1000;
        for (var i = 0; i < n; i++) { gauge.Value = i % 120; bmp.Render(gauge); }
        sw.Stop();
        bytes = GC.GetAllocatedBytesForCurrentThread() - bytes;
        if (framesRoot is not null) output.WriteLine($"frames saved under {framesRoot}");
        output.WriteLine($"per frame: {sw.Elapsed.TotalMilliseconds / n:0.000} ms, {bytes / n / 1024.0:0.0} KB allocated");
    }
}
