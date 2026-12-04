using LlamaLauncher.Services;

namespace LlamaLauncher.Models;

/// <summary>
/// Root of the JSON config file: global paths plus a map of
/// gguf file name -> its <see cref="ModelConfig"/>.
/// </summary>
public sealed class AppConfig
{
    public string LlamaServerPath { get; set; } = @"C:\llama\llama-server.exe";
    /// <summary>Empty until the user picks the folder in Setup (new installs ship no machine-specific path).</summary>
    public string ModelsFolder { get; set; } = string.Empty;

    /// <summary>
    /// Whether this machine uses OpenCode and LlamaLauncher should manage its config. When false,
    /// Setup hides the OpenCode path, loading a model never asks about OpenCode, and the main
    /// window hides its status. Null in configs written before 2.3: read as "a path is set".
    /// </summary>
    public bool? UseOpenCode { get; set; }

    /// <summary>Whether this machine uses Claude Code (see <see cref="UseOpenCode"/>).</summary>
    public bool? UseClaudeCode { get; set; }

    /// <summary>Whether this machine uses Kilo (see <see cref="UseOpenCode"/>).</summary>
    public bool? UseKilo { get; set; }

    /// <summary>Path to the OpenCode config to keep in sync. Empty disables syncing.</summary>
    public string OpenCodePath { get; set; } = string.Empty;

    /// <summary>When true, loading a model rewrites the matching model's limit.context in opencode.json.</summary>
    public bool SyncOpenCodeOnLoad { get; set; } = true;

    /// <summary>
    /// Where to write the native llama.cpp INI preset (the <c>--models-preset</c> router file).
    /// Empty falls back to <c>config.ini</c> next to the executable.
    /// </summary>
    public string PresetIniPath { get; set; } = string.Empty;

    /// <summary>When true, every config save also rewrites the llama-server INI preset.</summary>
    public bool WritePresetIni { get; set; } = true;

    /// <summary>
    /// Ids from <see cref="McpCatalog"/> to enable in opencode.json. Catalog servers not
    /// listed are disabled (never deleted) when agent tools are applied.
    /// </summary>
    public List<string> EnabledMcpServers { get; set; } = McpCatalog.DefaultEnabledIds();

    /// <summary>
    /// Turns on OpenCode's built-in LSP servers, including C#. OpenCode disables every
    /// LSP server when its config has no "lsp" key.
    /// </summary>
    public bool OpenCodeEnableLsp { get; set; } = true;

    /// <summary>
    /// YOLO-DANGEROUS: writes a "permission" block to opencode.json that lets the agent run
    /// any shell command, edit any file, and reach outside the project without asking.
    /// </summary>
    public bool OpenCodeYoloDangerous { get; set; }

    /// <summary>
    /// Path to the Claude Code settings.json to keep in sync (normally
    /// %USERPROFILE%\.claude\settings.json, or a \\wsl.localhost\... path when Claude Code
    /// runs in WSL). Empty disables Claude Code syncing.
    /// </summary>
    public string ClaudeCodeSettingsPath { get; set; } = string.Empty;

    /// <summary>When true, loading a model points Claude Code at it (model, URL, context window).</summary>
    public bool SyncClaudeCodeOnLoad { get; set; } = true;

    /// <summary>
    /// YOLO-DANGEROUS for Claude Code: sets permissions.defaultMode to bypassPermissions so
    /// every tool runs without asking.
    /// </summary>
    public bool ClaudeCodeYoloDangerous { get; set; }

    /// <summary>
    /// Path to the Kilo config (kilo.json or kilo.jsonc) to keep in sync. Empty disables Kilo
    /// syncing. Setup's "Use default" fills it from Kilo's own lookup (KILO_CONFIG_DIR, then
    /// XDG_CONFIG_HOME or ~/.config).
    /// </summary>
    public string KiloConfigPath { get; set; } = string.Empty;

    /// <summary>When true, loading a model points Kilo at it (provider, model entry, context window).</summary>
    public bool SyncKiloOnLoad { get; set; } = true;

    /// <summary>
    /// YOLO-DANGEROUS for Kilo: writes a "permission" block that allows every tool without asking.
    /// </summary>
    public bool KiloYoloDangerous { get; set; }

    /// <summary>
    /// Per-tool Kilo permission actions ("allow", "ask", "deny") keyed by tool name. A tool that is
    /// missing here is left as is in kilo.json. Ignored while <see cref="KiloYoloDangerous"/> is on.
    /// </summary>
    public Dictionary<string, string> KiloPermissions { get; set; } = new();

    /// <summary>
    /// Which tools the "Add GitHub authentication" card last targeted. The token itself is never
    /// saved here: it lives only in the GITHUB_PERSONAL_ACCESS_TOKEN environment variable.
    /// </summary>
    public bool GitHubAuthKilo { get; set; }
    public bool GitHubAuthOpenCode { get; set; }
    public bool GitHubAuthClaudeCode { get; set; }

    /// <summary>
    /// When true (the default), the GitHub server is set up read-only: the agents can read issues,
    /// pull requests and code but cannot push, merge or edit anything on GitHub.
    /// </summary>
    public bool GitHubReadOnly { get; set; } = true;

    /// <summary>Pushover account and the events sent to it (Setup's "Push notifications" card).</summary>
    public PushSettings Push { get; set; } = new();

    /// <summary>When true, the app asks GitHub for a newer release each time it starts.</summary>
    public bool CheckForUpdatesOnStartup { get; set; } = true;

    /// <summary>A release version the user chose to skip (e.g. "1.7"); it isn't offered again.</summary>
    public string SkippedUpdateVersion { get; set; } = string.Empty;

    /// <summary>How often the live gauges ask llama-server for progress, in milliseconds.</summary>
    public int TelemetryRefreshMs { get; set; } = 500;

    /// <summary>Seconds the tok/s needle is averaged over. 0 shows the raw rate.</summary>
    public double TelemetrySmoothingSeconds { get; set; } = 2.0;

    /// <summary>When true, the best generation speed is saved per profile and shown on the dial.</summary>
    public bool RememberBestTps { get; set; } = true;

    /// <summary>No longer used: the live gauges read every GPU and combine the ones the running model uses.</summary>
    public int GpuIndex { get; set; }

    /// <summary>
    /// The machine's graphics cards as picked in Setup, in nvidia-smi order. Empty uses the
    /// GPUs nvidia-smi reports. The Garage and tune sheet check fit against these cards.
    /// </summary>
    public List<GpuSlotConfig> GpuCards { get; set; } = new();

    /// <summary>
    /// Single card from version 2.2's picker (a <see cref="GpuCatalog"/> id, "custom", or
    /// empty for automatic). Read once into <see cref="GpuCards"/>, then cleared.
    /// </summary>
    public string GpuCardId { get; set; } = GpuCatalog.AutoId;

    /// <summary>Card memory in GB for a "custom" <see cref="GpuCardId"/> (version 2.2).</summary>
    public double CustomGpuMemoryGb { get; set; } = 16;

    public Dictionary<string, ModelConfig> Models { get; set; } = new();
}
