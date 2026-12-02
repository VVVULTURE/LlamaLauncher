using System.Diagnostics;
using System.IO;
using System.Text.Json;
using LlamaLauncher.Models;

namespace LlamaLauncher.Services;

/// <summary>
/// Reads and writes the application's JSON config file.
///
/// Storage location is chosen so the app works both as a portable build and as an
/// installed one:
///   * Portable / dev: if a <c>llama-models.json</c> sits next to the executable
///     and that folder is writable (a zip drop or <c>dotnet run</c>), it is used
///     in place, matching the original behaviour.
///   * Installed: otherwise config lives under a per-user data directory
///     (<c>%APPDATA%\LlamaLauncher</c> on Windows, <c>~/.config/LlamaLauncher</c>
///     on Linux/macOS), because an install under Program Files is not writable.
///     On first run it is seeded from the bundled default next to the executable.
/// </summary>
public sealed class ConfigService
{
    private const string ConfigFileName = "llama-models.json";

    private static readonly JsonSerializerOptions Options = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true
    };

    /// <summary>Full path to the active config file.</summary>
    public string ConfigPath { get; }

    /// <summary>Directory that holds the active config (and the default preset location).</summary>
    public string DataDirectory { get; }

    public ConfigService(string? configPath = null)
    {
        if (configPath is not null)
        {
            // Full path first: a bare file name has no directory part, and an empty
            // DataDirectory would put the run history and preset in the working directory.
            ConfigPath = Path.GetFullPath(configPath);
            DataDirectory = Path.GetDirectoryName(ConfigPath) ?? AppContext.BaseDirectory;
            return;
        }

        var baseDir = AppContext.BaseDirectory;
        var localConfig = Path.Combine(baseDir, ConfigFileName);

        if (File.Exists(localConfig) && IsWritable(baseDir))
        {
            // Portable / dev: keep everything next to the executable.
            DataDirectory = baseDir;
            ConfigPath = localConfig;
        }
        else
        {
            // Installed: use a per-user data directory that is always writable.
            DataDirectory = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                "LlamaLauncher");
            Directory.CreateDirectory(DataDirectory);
            ConfigPath = Path.Combine(DataDirectory, ConfigFileName);

            // Seed the profiles that ship next to the exe on first run.
            if (!File.Exists(ConfigPath) && File.Exists(localConfig))
            {
                try { File.Copy(localConfig, ConfigPath); }
                catch (Exception ex)
                {
                    // Reported through LoadWarning so a first run doesn't show an unexplained empty list.
                    _seedWarning = $"Could not copy the bundled profiles from {localConfig} to {ConfigPath} " +
                                   $"({ex.Message}); starting with an empty profile list.";
                    Debug.WriteLine(_seedWarning);
                }
            }
        }
    }

    private readonly string? _seedWarning;

    /// <summary>Path of the previous config, kept by every <see cref="Save"/>.</summary>
    public string BackupPath => ConfigPath + ".bak";

    /// <summary>
    /// Set by <see cref="Load"/> when the config couldn't be read as-is (what happened and
    /// what was done about it), so the app can say so instead of starting over silently.
    /// Null after a clean load.
    /// </summary>
    public string? LoadWarning { get; private set; }

    public AppConfig Load()
    {
        LoadWarning = null;
        if (!File.Exists(ConfigPath))
        {
            LoadWarning = _seedWarning;
            return new AppConfig();
        }

        if (TryRead(ConfigPath, out var cfg, out var error))
            return cfg;

        // The file is there but unreadable. Keep a copy before anything can overwrite it,
        // then fall back to the backup from the last good save if there is one.
        var preserved = PreserveUnreadable();
        var kept = preserved is null
            ? "The file could not be copied aside, so it may be replaced on the next save."
            : $"The unreadable file was kept as {preserved}.";

        if (File.Exists(BackupPath) && TryRead(BackupPath, out var backup, out _))
        {
            LoadWarning = $"Config could not be read ({error}). Restored profiles from {BackupPath}. {kept}";
            Debug.WriteLine(LoadWarning);
            return backup;
        }

        LoadWarning = $"Config could not be read ({error}) and no usable backup was found; starting with an empty config. {kept}";
        Debug.WriteLine(LoadWarning);
        return new AppConfig();
    }

    /// <summary>
    /// Writes the config crash-safely (temp file + rename), keeping the previous version
    /// as <see cref="BackupPath"/>.
    /// </summary>
    public void Save(AppConfig config)
    {
        var json = JsonSerializer.Serialize(config, Options);
        AtomicFile.WriteAllText(ConfigPath, json, BackupPath);
    }

    private static bool TryRead(string path, out AppConfig config, out string error)
    {
        config = null!;
        error = string.Empty;
        try
        {
            var json = File.ReadAllText(path);
            var cfg = JsonSerializer.Deserialize<AppConfig>(json, Options);
            if (cfg is null)
            {
                error = "file is empty or null";
                return false;
            }

            cfg.Models ??= new Dictionary<string, ModelConfig>();
            config = cfg;
            return true;
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException or NotSupportedException)
        {
            error = ex.Message;
            return false;
        }
    }

    /// <summary>Copies the unreadable config to a timestamped name; returns that path, or null if it failed.</summary>
    private string? PreserveUnreadable()
    {
        try
        {
            var stamp = DateTime.Now.ToString("yyyyMMdd-HHmmss", System.Globalization.CultureInfo.InvariantCulture);
            var dir = Path.GetDirectoryName(ConfigPath) ?? string.Empty;
            var name = Path.GetFileNameWithoutExtension(ConfigPath);
            var target = Path.Combine(dir, $"{name}.unreadable-{stamp}.json");
            File.Copy(ConfigPath, target, overwrite: true);
            return target;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static bool IsWritable(string dir)
    {
        try
        {
            var probe = Path.Combine(dir, ".write-test-" + Guid.NewGuid().ToString("N"));
            File.WriteAllText(probe, string.Empty);
            File.Delete(probe);
            return true;
        }
        catch
        {
            return false;
        }
    }
}
