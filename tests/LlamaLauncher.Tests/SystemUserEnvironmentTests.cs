using System.Diagnostics;
using LlamaLauncher.Services;
using Xunit;

namespace LlamaLauncher.Tests;

/// <summary>
/// Exercises the real per-user environment with a throw-away variable name (never the real token
/// variable), and checks from a separate process that the value really persisted.
/// </summary>
public class SystemUserEnvironmentTests
{
    // Elsewhere the class only changes this process, so there is nothing persistent to check.
    [WindowsFact]
    public void ValueIsPersistedForNewProcesses_AndCanBeDeleted()
    {

        var name = "LLAMALAUNCHER_TEST_" + Guid.NewGuid().ToString("N")[..12].ToUpperInvariant();
        var env = new SystemUserEnvironment();
        try
        {
            Assert.Null(env.Set(name, "value-123"));
            Assert.Equal("value-123", env.Get(name));
            Assert.Equal("value-123", ReadFromFreshProcess(name));      // survives: a new process sees it

            Assert.Null(env.Set(name, null));
            Assert.Null(env.Get(name));
            Assert.Equal("", ReadFromFreshProcess(name));
        }
        finally
        {
            Environment.SetEnvironmentVariable(name, null, EnvironmentVariableTarget.User);
            Environment.SetEnvironmentVariable(name, null);
        }
    }

    /// <summary>Reads the per-user value straight from the registry, the way a newly started program would get it.</summary>
    private static string ReadFromFreshProcess(string name)
    {
        var psi = new ProcessStartInfo("powershell", ["-NoProfile", "-Command",
            $"[Environment]::GetEnvironmentVariable('{name}','User')"])
        { RedirectStandardOutput = true, UseShellExecute = false, CreateNoWindow = true };
        using var p = Process.Start(psi)!;
        var text = p.StandardOutput.ReadToEnd().Trim();
        p.WaitForExit();
        return text;
    }
}
