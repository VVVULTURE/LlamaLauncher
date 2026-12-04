using System.Collections.Generic;
using System.IO;
using System.Linq;
using LlamaLauncher.Models;
using LlamaLauncher.Services;
using LlamaLauncher.ViewModels;
using Xunit;

namespace LlamaLauncher.Tests;

/// <summary>
/// The Setup "Coding agents" picker: only picked agents get a path in Setup and a tick box when a
/// model loads, and the user can skip any of them for one load. The tests that need the headless
/// UI thread live in <see cref="UiSmokeTests"/> (see the note there).
/// </summary>
public class AgentSelectionTests
{
    /// <summary>A saved profile for the load tests in <see cref="UiSmokeTests"/>.</summary>
    internal static ModelConfig Profile() => new()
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
}
