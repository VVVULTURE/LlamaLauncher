using LlamaLauncher.Models;
using LlamaLauncher.Services;
using LlamaLauncher.ViewModels;
using Xunit;

namespace LlamaLauncher.Tests;

public class KiloSettingsPersistenceTests
{
    [Fact]
    public void KiloSettings_SurviveSaveAndLoad()
    {
        using var t = new TempDir();
        var svc = new ConfigService(t.File("llama-models.json"));
        var cfg = svc.Load();
        cfg.KiloConfigPath = @"P:\KiloCode\kilo.json";
        cfg.SyncKiloOnLoad = false;
        cfg.KiloYoloDangerous = true;
        cfg.KiloPermissions = new() { ["bash"] = "ask", ["edit"] = "deny" };
        svc.Save(cfg);

        var back = new ConfigService(t.File("llama-models.json")).Load();
        Assert.Equal(@"P:\KiloCode\kilo.json", back.KiloConfigPath);
        Assert.False(back.SyncKiloOnLoad);
        Assert.True(back.KiloYoloDangerous);
        Assert.Equal("ask", back.KiloPermissions["bash"]);
        Assert.Equal("deny", back.KiloPermissions["edit"]);
    }

    [Fact]
    public void ConfigWrittenByVersion28_LoadsWithKiloDefaults()
    {
        using var t = new TempDir();
        var path = t.Write("llama-models.json", """{ "LlamaServerPath": "C:\llama\llama-server.exe", "ModelsFolder": "C:\m", "Models": {} }""");
        var cfg = new ConfigService(path).Load();
        Assert.Equal(string.Empty, cfg.KiloConfigPath);
        Assert.True(cfg.SyncKiloOnLoad);
        Assert.NotEqual(true, cfg.UseKilo);                                         // no path, so not picked (null reads as not picked)
        Assert.False(cfg.KiloYoloDangerous);
        Assert.NotNull(cfg.KiloPermissions);
        Assert.Empty(cfg.KiloPermissions);
    }
}
