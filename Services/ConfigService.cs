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
            // Installed: use a per-user data directory that is always writable. ApplicationData
            // can come back empty (no HOME on a minimal Linux session); a bare "LlamaLauncher"
            // would then be a folder under whatever the working directory happens to be.
            var userData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
            if (string.IsNullOrEmpty(userData))
                userData = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            if (string.IsNullOrEmpty(userData))
            {
                userData = baseDir;
                _seedWarning = "Your user settings folder could not be found, so settings are kept next to " +
                               $"LlamaLauncher in {Path.Combine(baseDir, "LlamaLauncher")}.";
            }
            DataDirectory = Path.Combine(Path.GetFullPath(userData), "LlamaLauncher");
            ConfigPath = Path.Combine(DataDirectory, ConfigFileName);
            try
            {
                Directory.CreateDirectory(DataDirectory);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
            {
                // Don't crash the main window's constructor: start with defaults and say why
                // settings can't be saved (every later save reports its own failure in the log).
                _seedWarning = $"Could not create the settings folder {DataDirectory} ({ex.Message}); " +
                               "settings and profiles can't be saved this session.";
                Debug.WriteLine(_seedWarning);
                return;
            }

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

        if (TryRead(ConfigPath, out var cfg, out var error, out var repairs))
        {
            if (repairs is not null)
            {
                // Dropped profiles would be gone for good after two saves (the .bak only keeps one
                // version back), so keep the file as it was.
                var copy = repairs.Contains("dropped", StringComparison.Ordinal) ? PreserveCopy("before-repair", skipIfSame: true) : null;
                LoadWarning = $"Config had entries that couldn't be used as-is and were repaired: {repairs}. " +
                              "The next save writes the repaired version." +
                              (copy is null ? string.Empty : $" The file as it was is kept as {copy}.");
            }
            return cfg;
        }

        // The file is there but unreadable. Keep a copy before anything can overwrite it,
        // then fall back to the backup from the last good save if there is one.
        var preserved = PreserveUnreadable();
        var kept = preserved is null
            ? "The file could not be copied aside, so it may be replaced on the next save."
            : $"The unreadable file was kept as {preserved}.";

        if (File.Exists(BackupPath) && TryRead(BackupPath, out var backup, out _, out _))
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

    private static bool TryRead(string path, out AppConfig config, out string error, out string? repairs)
    {
        config = null!;
        error = string.Empty;
        repairs = null;
        try
        {
            var json = File.ReadAllText(path);
            var cfg = JsonSerializer.Deserialize<AppConfig>(json, Options);
            if (cfg is null)
            {
                error = "file is empty or null";
                return false;
            }

            repairs = Normalize(cfg);
            config = cfg;
            return true;
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException or NotSupportedException)
        {
            error = ex.Message;
            return false;
        }
    }

    /// <summary>
    /// The file is meant to be hand-editable, and JSON null deserializes into the app's
    /// non-nullable properties. Replaces those nulls with defaults (and drops null profiles) so
    /// one stray null can't crash the UI later. Returns what was repaired, or null.
    /// </summary>
    internal static string? Normalize(AppConfig cfg)
    {
        var notes = new List<string>();
        var defaults = new AppConfig();

        cfg.LlamaServerPath ??= defaults.LlamaServerPath;
        cfg.ModelsFolder ??= defaults.ModelsFolder;
        cfg.OpenCodePath ??= string.Empty;
        cfg.PresetIniPath ??= string.Empty;
        cfg.ClaudeCodeSettingsPath ??= string.Empty;
        cfg.KiloConfigPath ??= string.Empty;
        cfg.SkippedUpdateVersion ??= string.Empty;

        // Configs from before the coding-agent picker have no Use* flags: keep every agent the
        // user had already pointed at a file, and leave the rest unselected.
        cfg.UseOpenCode ??= !string.IsNullOrWhiteSpace(cfg.OpenCodePath);
        cfg.UseClaudeCode ??= !string.IsNullOrWhiteSpace(cfg.ClaudeCodeSettingsPath);
        cfg.UseKilo ??= !string.IsNullOrWhiteSpace(cfg.KiloConfigPath);
        cfg.GpuCardId ??= defaults.GpuCardId;

        cfg.Push ??= new PushSettings();
        cfg.Push.UserKey ??= string.Empty;
        cfg.Push.AppToken ??= string.Empty;
        cfg.Push.Device ??= string.Empty;
        cfg.Push.AgentHost ??= string.Empty;
        cfg.Push.ListenerSecret ??= string.Empty;
        if (cfg.Push.ListenPort is < 1024 or > 65535)
        {
            notes.Add($"push notification port {cfg.Push.ListenPort} is out of range, reset to {PushSettings.DefaultListenPort}");
            cfg.Push.ListenPort = PushSettings.DefaultListenPort;
        }
        // EnabledMcpServers stays nullable on purpose: null means "never chosen, use the defaults".

        if (cfg.GpuCards is null)
            cfg.GpuCards = new List<GpuSlotConfig>();
        else if (cfg.GpuCards.RemoveAll(c => c is null) > 0)
            notes.Add("empty graphics card lines removed");
        foreach (var card in cfg.GpuCards)
            card.CardId ??= string.Empty;

        if (cfg.Models is null)
        {
            cfg.Models = new Dictionary<string, ModelConfig>();
            return notes.Count == 0 ? null : string.Join("; ", notes);
        }

        var fixedModels = new Dictionary<string, ModelConfig>(cfg.Models.Comparer);
        foreach (var (key, model) in cfg.Models)
        {
            if (model is null)
            {
                notes.Add($"empty profile \"{key}\" dropped");
                continue;
            }

            var blank = new ModelConfig();
            model.FileName ??= string.Empty;
            model.Alias ??= string.Empty;
            model.Host ??= blank.Host;
            model.GpuDevices ??= string.Empty;
            model.SplitMode ??= string.Empty;
            model.TensorSplit ??= string.Empty;
            model.SpecType ??= string.Empty;
            model.CacheTypeK ??= string.Empty;
            model.CacheTypeV ??= string.Empty;
            model.ChatTemplateKwargs ??= string.Empty;
            model.ChatTemplateFile ??= string.Empty;
            model.ExtraArgs ??= string.Empty;

            if (model.FileName.Length == 0)
            {
                notes.Add($"profile \"{key}\" has no model file and was dropped");
                continue;
            }

            // The dictionary key is the profile's identity; keep the name in step with it.
            if (!string.Equals(model.ProfileName, key, StringComparison.Ordinal))
            {
                if (!string.IsNullOrEmpty(model.ProfileName))
                    notes.Add($"profile \"{key}\" had a different name inside (\"{model.ProfileName}\")");
                model.ProfileName = key;
            }

            fixedModels[key] = model;
        }
        cfg.Models = fixedModels;

        return notes.Count == 0 ? null : string.Join("; ", notes);
    }

    /// <summary>Copies the unreadable config to a timestamped name; returns that path, or null if it failed.</summary>
    private string? PreserveUnreadable() => PreserveCopy("unreadable", skipIfSame: false);

    /// <summary>
    /// Copies the config to "&lt;name&gt;.&lt;kind&gt;-&lt;timestamp&gt;.json" beside it; returns that path, or null if
    /// it failed. With <paramref name="skipIfSame"/>, an earlier copy with the same content is reused.
    /// </summary>
    private string? PreserveCopy(string kind, bool skipIfSame)
    {
        try
        {
            var dir = Path.GetDirectoryName(ConfigPath) ?? string.Empty;
            var name = Path.GetFileNameWithoutExtension(ConfigPath);
            if (skipIfSame)
            {
                var current = File.ReadAllBytes(ConfigPath);
                foreach (var earlier in Directory.EnumerateFiles(dir, $"{name}.{kind}-*.json"))
                    if (File.ReadAllBytes(earlier).AsSpan().SequenceEqual(current))
                        return earlier;
            }

            var stamp = DateTime.Now.ToString("yyyyMMdd-HHmmss", System.Globalization.CultureInfo.InvariantCulture);
            // Never overwrite an earlier copy: two in the same second get -2, -3...
            var target = Path.Combine(dir, $"{name}.{kind}-{stamp}.json");
            for (var n = 2; File.Exists(target); n++)
                target = Path.Combine(dir, $"{name}.{kind}-{stamp}-{n}.json");
            File.Copy(ConfigPath, target, overwrite: false);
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
