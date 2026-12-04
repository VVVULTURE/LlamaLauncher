using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.VisualTree;
using LlamaLauncher.Models;
using LlamaLauncher.Services;
using LlamaLauncher.ViewModels;
using Xunit;

namespace LlamaLauncher.Tests;

/// <summary>
/// The Setup "Coding agents" picker: only picked agents get a path in Setup and a tick box when a
/// model loads, and the user can skip any of them for one load.
/// </summary>
public class AgentSelectionTests
{
    private static ModelConfig Profile() => new()
    {
        ProfileName = "test-profile",
        FileName = "test.gguf",
        Alias = "test-model",
        ContextSize = 32768
    };

    // ---- Config -----------------------------------------------------------------------

    [Fact]
    public void OldConfig_PicksOnlyTheAgentsThatHadAPath()
    {
        using var t = new TempDir();
        var path = t.Write("llama-models.json",
            """{ "OpenCodePath": "C:\\oc\\opencode.json", "ClaudeCodeSettingsPath": "", "Models": {} }""");

        var cfg = new ConfigService(path).Load();

        Assert.True(cfg.UseOpenCode);
        Assert.False(cfg.UseClaudeCode);
        Assert.False(cfg.UseKilo);
    }

    [Fact]
    public void AgentChoices_SurviveSaveAndLoad_AndKeepThePathOfAnUnpickedAgent()
    {
        using var t = new TempDir();
        var svc = new ConfigService(t.File("llama-models.json"));
        var cfg = svc.Load();
        cfg.UseOpenCode = false;
        cfg.OpenCodePath = @"C:\oc\opencode.json";     // kept for when it is picked again
        cfg.UseKilo = true;
        svc.Save(cfg);

        var back = new ConfigService(t.File("llama-models.json")).Load();
        Assert.False(back.UseOpenCode);
        Assert.Equal(@"C:\oc\opencode.json", back.OpenCodePath);
        Assert.True(back.UseKilo);
        Assert.False(back.UseClaudeCode);
    }

    [Fact]
    public void NothingPicked_TheAgentsAreOff_AndTheApplyButtonsAreDisabled()
    {
        var vm = new MainViewModel { OpenCodePath = "o.json", KiloPath = "k.json", ClaudeCodePath = "s.json" };

        Assert.True(vm.HasNoAgentClients);
        Assert.False(vm.OpenCodeOn);
        Assert.False(vm.ClaudeCodeOn);
        Assert.False(vm.KiloOn);
        Assert.False(vm.ApplyOpenCodeFeaturesCommand.CanExecute(null));
        Assert.False(vm.ApplyKiloFeaturesCommand.CanExecute(null));
        Assert.StartsWith("Not used", vm.KiloStatus);

        vm.UseKilo = true;
        Assert.True(vm.HasAgentClients);
        Assert.True(vm.KiloOn);
        Assert.True(vm.ApplyKiloFeaturesCommand.CanExecute(null));
        Assert.False(vm.OpenCodeOn);
    }

    [Fact]
    public void GitHub_IgnoresTheTickOfAnAgentThatIsNotPicked()
    {
        var vm = new MainViewModel { GitHubKilo = true, GitHubToken = "ghp_" + new string('a', 36) };
        Assert.False(vm.AddGitHubAuthCommand.CanExecute(null));

        vm.UseKilo = true;
        Assert.True(vm.AddGitHubAuthCommand.CanExecute(null));
    }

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

        await vm.SyncAgentsAfterLoadAsync(Profile(), isServing: () => true);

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

        await vm.SyncAgentsAfterLoadAsync(Profile(), isServing: () => true);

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

        await vm.SyncAgentsAfterLoadAsync(Profile(), isServing: () => true);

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
}
