using System.IO;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using LlamaLauncher.Models;

namespace LlamaLauncher.Services;

/// <summary>What LlamaLauncher turns on in Kilo besides the model itself.</summary>
/// <param name="Catalog">Every MCP server the launcher manages.</param>
/// <param name="EnabledIds">Catalog ids to enable; the rest are disabled (never deleted).</param>
/// <param name="YoloDangerous">Write a permission block that allows every tool without asking.</param>
/// <param name="Permissions">
/// Per-tool actions ("allow", "ask", "deny") keyed by <see cref="KiloPermissions"/> tool names.
/// Tools that are absent or not a valid action are left untouched. Ignored while YOLO is on.
/// </param>
public sealed record KiloFeatures(
    IReadOnlyList<McpServerDefinition> Catalog,
    IReadOnlySet<string> EnabledIds,
    bool YoloDangerous = false,
    IReadOnlyDictionary<string, string>? Permissions = null);

/// <summary>
/// Keeps a Kilo config (<c>kilo.json</c> / <c>kilo.jsonc</c>) pointed at the loaded model,
/// the selected MCP servers, and the chosen tool permissions.
/// <para>
/// Kilo is an OpenCode descendant but is not OpenCode: the differences that matter here were
/// verified against the installed Kilo CLI 7.8.40 and are why this is its own service.
/// Models use the legacy <c>provider</c> key (the newer <c>providers</c> key is rejected by
/// 7.8.40), tool support is <c>tool_call</c> (OpenCode's <c>supportsToolCalls</c> is silently
/// dropped), the schema URL differs, and Kilo itself can validate a config before it is written.
/// </para>
/// <para>
/// Safety: the first change to an existing file copies it to <c>*.llamalauncher.bak</c>; every
/// write keeps the previous version as <c>*.llamalauncher.prev</c>; writes are crash-safe
/// (<see cref="AtomicFile"/>); and the candidate is checked with <c>kilo config check</c>
/// first, so a config Kilo would reject is never written.
/// </para>
/// </summary>
public sealed class KiloSyncService
{
    /// <param name="Ok">The config is in the requested state (written, or already was).</param>
    /// <param name="Wrote">The file was actually modified.</param>
    public readonly record struct Result(bool Ok, bool Wrote, string Message);

    internal const string ProviderId = "llama-local";
    internal const string SchemaUrl = "https://app.kilo.ai/config.json";
    internal const string BackupSuffix = ".llamalauncher.bak";
    internal const string PrevSuffix = ".llamalauncher.prev";

    private static readonly JsonSerializerOptions WriteOptions = new()
    {
        WriteIndented = true,
        // Keep &, <, > and non-ASCII readable instead of & escapes in the user's file.
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    private readonly KiloCli? _cli;
    private readonly Func<string, bool> _commandExists;
    private readonly Func<string, bool> _environmentVariableSet;

    /// <param name="cli">Validates candidates with Kilo itself; null skips that check.</param>
    public KiloSyncService(KiloCli? cli = null)
        : this(cli, CommandLocator.Exists, CommandLocator.EnvironmentVariableSet)
    {
    }

    /// <summary>Lets tests decide which commands and environment variables exist.</summary>
    internal KiloSyncService(KiloCli? cli, Func<string, bool> commandExists, Func<string, bool> environmentVariableSet)
    {
        _cli = cli;
        _commandExists = commandExists;
        _environmentVariableSet = environmentVariableSet;
    }

    // ---- Where the config lives ----------------------------------------------------

    /// <summary>
    /// The file Kilo reads that LlamaLauncher should edit: the one whose values win. When
    /// <c>KILO_CONFIG_DIR</c> is set, that directory is loaded after the global one, so it is used;
    /// otherwise the global directory is <c>$XDG_CONFIG_HOME/kilo</c> or <c>~/.config/kilo</c>.
    /// Within a directory the file Kilo loads last wins (see <see cref="LoadOrder"/>); with none, a
    /// new file is created under the name Kilo itself would use.
    /// </summary>
    public static string DefaultConfigPath()
    {
        var configDir = KiloConfigDirFromEnvironment();
        if (configDir is not null)
            return PickFile(configDir, isConfigDir: true);
        return PickFile(GlobalConfigDir(), isConfigDir: false);
    }

    /// <summary><c>$XDG_CONFIG_HOME/kilo</c>, else <c>~/.config/kilo</c> (Kilo's Global.Path.config).</summary>
    internal static string GlobalConfigDir()
    {
        var xdg = Environment.GetEnvironmentVariable("XDG_CONFIG_HOME");
        var baseDir = !string.IsNullOrWhiteSpace(xdg)
            ? xdg.Trim()
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".config");
        return Path.Combine(baseDir, "kilo");
    }

    private static string? KiloConfigDirFromEnvironment()
    {
        var dir = Environment.GetEnvironmentVariable("KILO_CONFIG_DIR");
        if (string.IsNullOrWhiteSpace(dir) && OperatingSystem.IsWindows())
            dir = (UserEnvironmentOverride ?? (name => Environment.GetEnvironmentVariable(name, EnvironmentVariableTarget.User)))
                ("KILO_CONFIG_DIR");
        return string.IsNullOrWhiteSpace(dir) ? null : dir.Trim();
    }

    /// <summary>
    /// Test hook: replaces the read of the user's saved (registry) environment, so tests do not pick
    /// up the machine's real <c>KILO_CONFIG_DIR</c>.
    /// </summary>
    internal static Func<string, string?>? UserEnvironmentOverride;

    /// <summary>
    /// The config files Kilo reads from one directory, in load order: a later file overrides the
    /// keys of an earlier one. Taken from Kilo 7.8.43's config loader. The global directory loads
    /// <c>config.json</c>, <c>kilo.json</c>, <c>kilo.jsonc</c>, <c>opencode.json</c>,
    /// <c>opencode.jsonc</c>; a <c>KILO_CONFIG_DIR</c>, <c>.kilo</c> or <c>.kilocode</c> directory
    /// loads <c>kilo.jsonc</c>, <c>kilo.json</c>, <c>opencode.jsonc</c>, <c>opencode.json</c>.
    /// </summary>
    internal static IReadOnlyList<string> LoadOrder(bool isConfigDir) => isConfigDir
        ? ["kilo.jsonc", "kilo.json", "opencode.jsonc", "opencode.json"]
        : ["config.json", "kilo.json", "kilo.jsonc", "opencode.json", "opencode.jsonc"];

    /// <summary>True for a directory Kilo reads with the <see cref="LoadOrder"/> of a config dir.</summary>
    internal static bool IsConfigDir(string dir)
    {
        var trimmed = dir.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        if (trimmed.EndsWith(".kilo", StringComparison.OrdinalIgnoreCase) ||
            trimmed.EndsWith(".kilocode", StringComparison.OrdinalIgnoreCase))
            return true;
        var env = KiloConfigDirFromEnvironment();
        return env is not null && SamePath(env, trimmed);
    }

    /// <summary>
    /// The existing file in <paramref name="dir"/> that Kilo loads last (its values win). With none,
    /// the last Kilo-named file in the order: <c>kilo.jsonc</c> in the global directory (what Kilo
    /// creates there itself), <c>kilo.json</c> in a config dir.
    /// </summary>
    internal static string PickFile(string dir, bool isConfigDir)
    {
        var order = LoadOrder(isConfigDir);
        for (var i = order.Count - 1; i >= 0; i--)
        {
            var candidate = Path.Combine(dir, order[i]);
            if (File.Exists(candidate)) return candidate;
        }
        return Path.Combine(dir, isConfigDir ? "kilo.json" : "kilo.jsonc");
    }

    /// <summary>Kept for callers that only know a directory: treats it as Kilo would.</summary>
    internal static string PickFile(string dir) => PickFile(dir, IsConfigDir(dir));

    private static bool SamePath(string a, string b)
    {
        try
        {
            return string.Equals(Path.GetFullPath(a).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar),
                                 Path.GetFullPath(b).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar),
                                 OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return false;
        }
    }

    /// <summary>Top-level keys LlamaLauncher writes; a later file that sets one of them overrides it.</summary>
    private static readonly string[] ManagedKeys = ["model", "small_model", "provider", "agent", "mcp", "permission"];

    /// <summary>
    /// Files Kilo loads after <paramref name="configPath"/> that set any key LlamaLauncher writes, so
    /// their values win over this file's. Covers later files in the same directory and, for the
    /// global directory, a <c>KILO_CONFIG_DIR</c>. Returns "file (keys)" lines; empty when none.
    /// Project-level <c>.kilo</c> folders are not checked: they depend on where Kilo is started.
    /// </summary>
    internal static IReadOnlyList<string> ShadowingFiles(string configPath)
    {
        var result = new List<string>();
        string dir, name;
        try
        {
            dir = Path.GetDirectoryName(Path.GetFullPath(configPath)) ?? string.Empty;
            name = Path.GetFileName(configPath);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return result;
        }
        if (dir.Length == 0) return result;

        var isConfigDir = IsConfigDir(dir);
        var order = LoadOrder(isConfigDir);
        var index = -1;
        for (var i = 0; i < order.Count; i++)
            if (string.Equals(order[i], name, StringComparison.OrdinalIgnoreCase)) index = i;

        var later = new List<string>();
        if (index >= 0)
            for (var i = index + 1; i < order.Count; i++)
                later.Add(Path.Combine(dir, order[i]));

        // KILO_CONFIG_DIR loads after the global directory.
        var envDir = KiloConfigDirFromEnvironment();
        if (!isConfigDir && envDir is not null && !SamePath(envDir, dir))
            later.AddRange(LoadOrder(isConfigDir: true).Select(f => Path.Combine(envDir, f)));

        foreach (var file in later)
        {
            if (!File.Exists(file)) continue;
            var keys = ManagedKeysIn(file);
            if (keys.Count > 0)
                result.Add($"{file} ({string.Join(", ", keys)})");
        }
        return result;
    }

    private static List<string> ManagedKeysIn(string file)
    {
        try
        {
            var text = File.ReadAllText(file);
            if (string.IsNullOrWhiteSpace(text)) return [];
            var node = JsonNode.Parse(text, documentOptions: new JsonDocumentOptions
            {
                CommentHandling = JsonCommentHandling.Skip,
                AllowTrailingCommas = true
            });
            return node is JsonObject obj ? ManagedKeys.Where(obj.ContainsKey).ToList() : [];
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
        {
            return [];
        }
    }

    /// <summary>A warning for the result message when later files override this one, or empty.</summary>
    private static string ShadowNote(string configPath)
    {
        var shadows = ShadowingFiles(configPath);
        if (shadows.Count == 0) return string.Empty;
        return "; WARNING: Kilo loads " + string.Join(" and ", shadows) + " after this file, so those values win. " +
               "Point Setup > Kilo at the last of them (Use default picks it), or remove the keys there";
    }

    // ---- Public operations -----------------------------------------------------------

    /// <summary>
    /// Ensures the config describes <paramref name="alias"/> (creating the file, provider and model
    /// entry if needed), sets its context, makes it the active model when
    /// <paramref name="switchActiveModel"/> is true, and applies <paramref name="features"/>.
    /// <paramref name="vision"/>: true declares image input, false withdraws it, null leaves it.
    /// </summary>
    public Result Sync(string configPath, string alias, string displayName, int context,
                       string host, int port, KiloFeatures? features = null,
                       bool switchActiveModel = true, bool? vision = null)
    {
        if (string.IsNullOrWhiteSpace(configPath))
            return new Result(false, false, "Kilo config path not set; skipped.");
        if (string.IsNullOrWhiteSpace(alias))
            return new Result(false, false, "Model has no alias; cannot configure a Kilo model entry.");
        if (context <= 0)
            return new Result(false, false, "Profile has no context size; Kilo needs it for the model limit.");

        if (!TryLoad(configPath, out var root, out var existed, out var lenient, out var error))
            return new Result(false, false, error);
        var original = root.DeepClone();

        if (!TryApplyModel(root, alias, displayName, context, host, port, existed, switchActiveModel, vision,
                           out var note, out error))
            return new Result(false, false, error);

        var plan = new YoloPlan();
        if (features is not null)
            note += "; " + ApplyFeatures(root, features, configPath, plan) + McpWarnings(features, configPath);
        note += ShadowNote(configPath);

        return Commit(configPath, root, original, existed, lenient, note, plan);
    }

    /// <summary>Applies only the MCP and permission selections, leaving model settings untouched.</summary>
    public Result ApplyFeatures(string configPath, KiloFeatures features)
    {
        if (string.IsNullOrWhiteSpace(configPath))
            return new Result(false, false, "Kilo config path not set; skipped.");

        if (!TryLoad(configPath, out var root, out var existed, out var lenient, out var error))
            return new Result(false, false, error);
        var original = root.DeepClone();

        var plan = new YoloPlan();
        var note = ApplyFeatures(root, features, configPath, plan) + McpWarnings(features, configPath) + ShadowNote(configPath);
        return Commit(configPath, root, original, existed, lenient, note, plan);
    }

    /// <summary>
    /// Makes sure the Kilo config has an enabled GitHub MCP server that reads its token from the
    /// GITHUB_PERSONAL_ACCESS_TOKEN environment variable. The token itself is never written.
    /// </summary>
    /// <param name="readOnly">True: GitHub's server offers its read tools only. False: read and write.
    /// Null: an existing entry's read-only setting is left as it is.</param>
    public Result ApplyGitHubAuth(string configPath, bool? readOnly = null) => EditGitHub(configPath, remove: false, readOnly);

    /// <summary>Removes the GitHub server entry, if it is exactly the one this app writes.</summary>
    public Result RemoveGitHubAuth(string configPath) => EditGitHub(configPath, remove: true, readOnly: null);

    private Result EditGitHub(string configPath, bool remove, bool? readOnly)
    {
        if (string.IsNullOrWhiteSpace(configPath))
            return new Result(false, false, "Kilo config path not set; skipped.");

        if (!TryLoad(configPath, out var root, out var existed, out var lenient, out var error))
            return new Result(false, false, error);
        if (remove && !existed)
            return new Result(true, false, "No Kilo config yet, so there is no GitHub server to remove.");

        var original = root.DeepClone();
        var note = (remove ? GitHubMcp.Remove(root) : GitHubMcp.Apply(root, readOnly, out _) + ProjectFolderNote(configPath))
                   + ShadowNote(configPath);
        return Commit(configPath, root, original, existed, lenient, note);
    }

    /// <summary>
    /// Kilo (checked in 7.8.40) also reads every <c>kilo.json(c)</c> / <c>opencode.json(c)</c> in the
    /// folder it is started in, and in each folder above that, as a project config. A project config
    /// may not use <c>{env:...}</c> in MCP headers, so Kilo then skips the GitHub server and shows
    /// "Config Warning: Skipped MCP "github": variable references are not allowed in project MCP
    /// headers". It does so even when the same file is also the global config (<c>KILO_CONFIG_DIR</c>).
    /// This note names the folder so the user can start Kilo somewhere else.
    /// </summary>
    internal static string ProjectFolderNote(string configPath)
    {
        string? dir;
        try { dir = Path.GetDirectoryName(Path.GetFullPath(configPath)); }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException) { return string.Empty; }
        if (string.IsNullOrEmpty(dir)) return string.Empty;
        return $"; NOTE: don't start Kilo in {dir} or a folder inside it. Kilo then also reads this file as a " +
               "project config, where {env:...} headers are not allowed, and skips the GitHub server with a " +
               "\"Config Warning\". Keep this config in a folder of its own and start Kilo in your project folder";
    }

    // ---- Model ---------------------------------------------------------------------

    private static bool TryApplyModel(JsonObject root, string alias, string displayName, int context,
                                      string host, int port, bool fileExisted, bool switchActiveModel,
                                      bool? vision, out string note, out string error)
    {
        note = string.Empty;
        error = string.Empty;

        // The newer layout (providers) is rejected by Kilo 7.8.40. If the file already uses it,
        // adding a second "provider" block would produce a mixed file, so stop and say why.
        if (root["providers"] is JsonObject && root["provider"] is not JsonObject)
        {
            error = "This Kilo config uses the newer \"providers\" layout, which the installed Kilo " +
                    "(7.8.40) does not accept and LlamaLauncher does not write. Nothing was changed.";
            return false;
        }

        if (root["provider"] is not JsonObject providers)
        {
            providers = new JsonObject();
            root["provider"] = providers;
        }

        var clientHost = ClientHost(host);
        var baseUrl = $"http://{clientHost}:{port}/v1";

        // 1) Update every existing entry that already matches the alias.
        var updated = 0;
        string? foundProvider = null;
        var urlNotes = new List<string>();
        foreach (var provider in providers)
        {
            if (provider.Value is not JsonObject providerObj) continue;
            if (providerObj["models"] is not JsonObject models) continue;
            if (models[alias] is not JsonObject model) continue;

            if (model["limit"] is not JsonObject limit)
            {
                limit = new JsonObject();
                model["limit"] = limit;
            }
            limit["context"] = context;
            if (limit["output"] is null)
                limit["output"] = OpenCodeDefaultOutput(context);

            // Several profiles can share one alias (e.g. 128K and 256K variants); the shown
            // name follows the profile just launched.
            if (!string.IsNullOrWhiteSpace(displayName))
                model["name"] = displayName;

            OpenCodeSyncService.ApplyVision(model, vision);
            urlNotes.Add(SyncBaseUrl(provider.Key, providerObj, baseUrl));

            foundProvider ??= provider.Key;
            updated++;
        }

        // 2) If nothing matched, create the entry under a target provider.
        var created = false;
        if (updated == 0)
        {
            var targetKey = ResolveTargetProvider(providers, baseUrl);
            if (providers[targetKey] is not JsonObject targetProvider)
            {
                targetProvider = NewProvider(baseUrl);
                providers[targetKey] = targetProvider;
            }
            if (targetProvider["models"] is not JsonObject targetModels)
            {
                targetModels = new JsonObject();
                targetProvider["models"] = targetModels;
            }

            var newModel = new JsonObject
            {
                ["name"] = string.IsNullOrWhiteSpace(displayName) ? alias : displayName,
                // Kilo's key is tool_call. OpenCode's "supportsToolCalls" is silently dropped by Kilo.
                ["tool_call"] = true,
                ["limit"] = new JsonObject { ["context"] = context, ["output"] = OpenCodeDefaultOutput(context) }
            };
            OpenCodeSyncService.ApplyVision(newModel, vision);
            targetModels[alias] = newModel;

            urlNotes.Add(SyncBaseUrl(targetKey, targetProvider, baseUrl));
            foundProvider = targetKey;
            created = true;
        }

        // Local prompt processing of a long context can take longer than Kilo's 5-minute wait for
        // the first response byte; on LlamaLauncher's own provider that wait is turned off.
        var timeoutNote = DisableFirstByteTimeout(providers, foundProvider);

        // 3) Point Kilo at this model.
        var activeNote = string.Empty;
        if (switchActiveModel && foundProvider is not null)
        {
            var qualified = $"{foundProvider}/{alias}";
            root["model"] = qualified;
            root["small_model"] = qualified;
            activeNote = $"; active model -> {qualified}" + PinAgentModels(root, qualified, foundProvider);
        }

        var verb = created ? (fileExisted ? "Added" : "Created Kilo config and added") : "Updated";
        var visionNote = vision switch
        {
            true => "; image input on",
            false => "; image input off",
            null => string.Empty
        };
        var urlNote = string.Join("", urlNotes.Where(n => n.Length > 0).Select(n => "; " + n));
        note = $"{verb} \"{alias}\" (context {context}){visionNote}{activeNote}{urlNote}{timeoutNote}";
        return true;
    }

    /// <summary>
    /// Kilo's primary agents (the ones its agent switcher offers). Kilo maps the older "build" key to
    /// "code". Subagents (general, explore) follow the model of the agent that starts them, and the
    /// title and summary agents use <c>small_model</c>, so they are not listed.
    /// </summary>
    internal static readonly IReadOnlyList<string> PrimaryAgents = ["code", "plan", "ask", "debug", "orchestrator"];

    /// <summary>
    /// Sets <c>agent.&lt;name&gt;.model</c> for Kilo's primary agents. Kilo's TUI saves the model last
    /// picked for each agent and prefers that saved pick over the top-level <c>model</c>, so without
    /// this a model chosen in Kilo earlier (a cloud model or an older local one) keeps being used and
    /// nothing reaches llama-server. An agent model in the config comes before the saved pick, and a
    /// pick made while Kilo runs still applies to that session. An agent whose model the user set to
    /// another provider is left alone and named in the note; an agent marked disabled is skipped.
    /// </summary>
    internal static string PinAgentModels(JsonObject root, string qualified, string providerKey)
    {
        if (root["agent"] is JsonValue)
            return "; agent models not set: \"agent\" is not an object";
        if (root["agent"] is not JsonObject agents)
        {
            agents = new JsonObject();
            root["agent"] = agents;
        }

        var kept = new List<string>();
        foreach (var name in PrimaryAgents)
        {
            // An existing "build" entry is Kilo's code agent; adding "code" beside it would replace it.
            var key = name == "code" && agents["code"] is null && agents["build"] is JsonObject ? "build" : name;

            if (agents[key] is null)
            {
                agents[key] = new JsonObject { ["model"] = qualified };
                continue;
            }
            if (agents[key] is not JsonObject entry) continue;
            if (IsTrue(entry["disable"]) || IsTrue(entry["disabled"])) continue;

            var current = entry["model"] is JsonValue v && v.TryGetValue<string>(out var m) ? m : null;
            if (current is null || current.Length == 0 || IsLocalModel(current, providerKey))
                entry["model"] = qualified;
            else if (!string.Equals(current, qualified, StringComparison.Ordinal))
                kept.Add($"{name} ({current})");
        }

        return kept.Count == 0
            ? "; Kilo agents use it too"
            : "; Kilo agents use it too, except ones you set to another model: " + string.Join(", ", kept);
    }

    private static bool IsLocalModel(string reference, string providerKey)
        => reference.StartsWith(providerKey + "/", StringComparison.Ordinal)
           || reference.StartsWith(ProviderId + "/", StringComparison.Ordinal);

    private static bool IsTrue(JsonNode? node) => node is JsonValue v && v.TryGetValue<bool>(out var b) && b;

    /// <summary>
    /// Writes <c>options.timeout: false</c> on LlamaLauncher's own provider when the user has not set a
    /// timeout. Kilo otherwise gives up when no response byte arrives within 5 minutes, which a large
    /// prompt on a local GPU can exceed. A provider the user owns is not changed.
    /// </summary>
    private static string DisableFirstByteTimeout(JsonObject providers, string? key)
    {
        if (!string.Equals(key, ProviderId, StringComparison.Ordinal)) return string.Empty;
        if (providers[ProviderId] is not JsonObject provider) return string.Empty;
        if (provider["options"] is not JsonObject options)
        {
            options = new JsonObject();
            provider["options"] = options;
        }
        if (options.ContainsKey("timeout")) return string.Empty;
        options["timeout"] = false;
        return "; request timeout off (long prompts on a local GPU can take minutes)";
    }

    /// <summary>Same per-response output ceiling the OpenCode and Claude Code syncs use.</summary>
    private static int OpenCodeDefaultOutput(int context) => Math.Clamp(context / 4, 4096, 32768);

    /// <summary>
    /// Keeps LlamaLauncher's own provider pointed at the server it launched (the OpenCode sync only
    /// sets this at creation, so a changed port would go stale). A provider the user owns is left
    /// alone, but a mismatch is reported.
    /// </summary>
    private static string SyncBaseUrl(string key, JsonObject provider, string baseUrl)
    {
        if (provider["options"] is not JsonObject options)
        {
            if (!string.Equals(key, ProviderId, StringComparison.Ordinal)) return string.Empty;
            options = new JsonObject();
            provider["options"] = options;
        }

        var current = options["baseURL"] is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;
        if (string.Equals(current, baseUrl, StringComparison.OrdinalIgnoreCase)) return string.Empty;

        if (string.Equals(key, ProviderId, StringComparison.Ordinal))
        {
            options["baseURL"] = baseUrl;
            return $"provider URL -> {baseUrl}";
        }
        return $"WARNING: provider \"{key}\" uses {(current ?? "no baseURL")}, not {baseUrl}; left as is";
    }

    /// <summary>
    /// LlamaLauncher's own provider if present; else an existing provider that already points at
    /// this server; else a new one. Unlike the OpenCode sync, a lone unrelated provider is never
    /// reused: a Kilo config often holds one cloud provider, and a local model must not land in it.
    /// </summary>
    private static string ResolveTargetProvider(JsonObject providers, string baseUrl)
    {
        if (providers[ProviderId] is JsonObject) return ProviderId;

        foreach (var p in providers)
        {
            if (p.Value is JsonObject obj &&
                obj["options"] is JsonObject o &&
                o["baseURL"] is JsonValue u && u.TryGetValue<string>(out var url) &&
                string.Equals(url, baseUrl, StringComparison.OrdinalIgnoreCase))
                return p.Key;
        }
        return ProviderId;
    }

    private static JsonObject NewProvider(string baseUrl) => new()
    {
        ["npm"] = "@ai-sdk/openai-compatible",
        ["name"] = "llama.cpp (LlamaLauncher)",
        ["options"] = new JsonObject
        {
            ["baseURL"] = baseUrl,
            ["apiKey"] = "local",
            ["timeout"] = false
        },
        ["models"] = new JsonObject()
    };

    private static string ClientHost(string host)
        => string.IsNullOrWhiteSpace(host) || host.Trim() == "0.0.0.0" ? "127.0.0.1" : host.Trim();

    // ---- Features (MCP + permissions) --------------------------------------------------

    private static string ApplyFeatures(JsonObject root, KiloFeatures features, string configPath, YoloPlan plan)
    {
        var mcpNote = OpenCodeSyncService.ApplyMcp(root, features.Catalog, features.EnabledIds);
        var permNote = ApplyPermissions(root, features.YoloDangerous, features.Permissions, configPath, plan);
        return $"{mcpNote}; {permNote}";
    }

    /// <summary>
    /// Warnings about ticked MCP servers that Kilo will list as failed: a local server whose command
    /// (roslyn-mcp, dnx, npx) is not installed where Kilo runs, and the GitHub server without its
    /// token variable. Kilo starts local servers itself from its own PATH, so this checks the same
    /// PATH a new terminal gets. When the config is inside WSL, Kilo runs there and nothing on this
    /// PC can be checked, so no warning is given. Never reads a variable's value.
    /// </summary>
    internal string McpWarnings(KiloFeatures features, string configPath)
    {
        if (RunsInWsl(configPath)) return string.Empty;

        var enabled = features.Catalog.Where(d => features.EnabledIds.Contains(d.Id)).ToList();
        var warnings = new List<string>();

        var missing = enabled
            .Where(d => d.Transport == McpTransport.Local && d.Command.Count > 0 && !_commandExists(d.Command[0]))
            .Select(d => $"{d.Id} needs \"{d.Command[0]}\" ({d.Requirement.TrimEnd('.')})")
            .ToList();
        if (missing.Count > 0)
            warnings.Add("WARNING: Kilo cannot start these MCP servers on this PC and will list them as failed: " +
                         string.Join("; ", missing) + ". Install what they need, or untick them under Agent tools");

        if (enabled.Any(d => string.Equals(d.Id, GitHubMcp.Id, StringComparison.OrdinalIgnoreCase))
            && !_environmentVariableSet(GitHubMcp.EnvVar))
            warnings.Add($"WARNING: {GitHubMcp.EnvVar} is not set, so the GitHub server cannot sign in " +
                         "(Setup > Add GitHub authentication, then restart the terminal Kilo runs in)");

        if (enabled.Any(d => d.Transport == McpTransport.Local && d.Command.Count > 0)
            && CommandLocator.PathQuoteWarning() is { Length: > 0 } pathWarning)
            warnings.Add(pathWarning);

        return warnings.Count == 0 ? string.Empty : "; " + string.Join("; ", warnings);
    }

    /// <summary>True for a config inside a WSL distribution (\\wsl$\... or \\wsl.localhost\...).</summary>
    internal static bool RunsInWsl(string configPath)
        => configPath.StartsWith(@"\\wsl$\", StringComparison.OrdinalIgnoreCase)
           || configPath.StartsWith(@"\\wsl.localhost\", StringComparison.OrdinalIgnoreCase)
           || configPath.StartsWith("//wsl$/", StringComparison.OrdinalIgnoreCase)
           || configPath.StartsWith("//wsl.localhost/", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// What YOLO needs done around the write: the permission block it replaces is stashed beside
    /// the config (the same <see cref="AgentConfigFile"/> stash OpenCode and Claude Code use), and
    /// a stash that has been put back is deleted.
    /// </summary>
    internal sealed class YoloPlan
    {
        public JsonObject? StashToWrite;
        public bool DeleteStashAfterSave;
    }

    private static JsonObject BuildYoloPermission()
    {
        var permission = new JsonObject();
        foreach (var key in KiloPermissions.YoloKeys)
            permission[key] = "allow";
        return permission;
    }

    /// <summary>
    /// YOLO on: replaces "permission" with an allow-everything block, first keeping whatever was
    /// there in a stash beside the file (when <paramref name="configPath"/> and
    /// <paramref name="plan"/> are given). YOLO off: when "permission" is still exactly that block,
    /// puts the stashed block back (or removes it if there was none), then applies the per-tool
    /// choices. A tool whose entry is a pattern map (for example <c>"bash": { "git *": "allow" }</c>)
    /// is the user's own and is never overwritten. Tools set to "leave as is" are not touched.
    /// </summary>
    internal static string ApplyPermissions(JsonObject root, bool yolo, IReadOnlyDictionary<string, string>? granular,
                                            string? configPath = null, YoloPlan? plan = null)
    {
        var yoloBlock = BuildYoloPermission();
        var current = root["permission"];
        var isYolo = current is not null && JsonNode.DeepEquals(current, yoloBlock);

        if (yolo)
        {
            if (isYolo)
                return "YOLO-DANGEROUS on (all tools allowed without asking)";

            var replaced = current is not null && current is not JsonObject { Count: 0 };
            var stashed = false;
            if (plan is not null && configPath is not null)
            {
                // A newer stash always wins: it holds the policy in force right before this switch-on.
                var stash = new JsonObject { ["hadPermission"] = current is not null };
                if (current is not null) stash["permission"] = current.DeepClone();
                plan.StashToWrite = stash;
                stashed = true;
            }

            root["permission"] = yoloBlock;
            if (!replaced)
                return "YOLO-DANGEROUS on (all tools allowed without asking)";
            return stashed
                ? "YOLO-DANGEROUS on (all tools allowed without asking; your previous permission block was replaced, " +
                  "saved, and comes back when YOLO is turned off)"
                : "YOLO-DANGEROUS on (all tools allowed without asking; your previous permission block was replaced, " +
                  "see the .llamalauncher.bak copy)";
        }

        var notes = new List<string>();
        if (isYolo)
        {
            if (plan is not null) plan.DeleteStashAfterSave = true;
            if (configPath is not null && AgentConfigFile.TryReadStash(configPath, out var saved)
                && saved!["permission"] is JsonNode previous)
            {
                root["permission"] = previous.DeepClone();
                notes.Add("YOLO-DANGEROUS off (your previous permission block restored)");
            }
            else
            {
                root.Remove("permission");
                notes.Add("YOLO-DANGEROUS off (permission block removed)");
            }
        }
        else
        {
            notes.Add("YOLO-DANGEROUS off");
        }

        var wanted = granular?
            .Where(kv => KiloPermissions.IsKnownTool(kv.Key) && KiloPermissions.IsValidAction(kv.Value))
            .ToList();
        if (wanted is { Count: > 0 })
        {
            if (root["permission"] is JsonValue)
            {
                // "permission": "allow" - one value for every tool. Splitting it would change meaning.
                notes.Add("tool permissions not applied: your permission is a single value, left as is");
            }
            else
            {
                if (root["permission"] is not JsonObject perm)
                {
                    perm = new JsonObject();
                    root["permission"] = perm;
                }

                int set = 0, kept = 0;
                foreach (var (tool, action) in wanted)
                {
                    if (perm[tool] is JsonObject) { kept++; continue; }
                    perm[tool] = action;
                    set++;
                }
                notes.Add($"permissions: {set} set" + (kept > 0 ? $", {kept} left as is (your own pattern rules)" : ""));
            }
        }
        return string.Join("; ", notes);
    }

    // ---- File I/O ----------------------------------------------------------------------

    private static bool TryLoad(string path, out JsonObject root, out bool existed, out bool lenient, out string error)
    {
        error = string.Empty;
        lenient = false;
        existed = File.Exists(path);

        if (!existed)
        {
            root = new JsonObject { ["$schema"] = SchemaUrl };
            return true;
        }

        try
        {
            var text = File.ReadAllText(path);
            if (string.IsNullOrWhiteSpace(text))
            {
                root = new JsonObject { ["$schema"] = SchemaUrl };
                return true;
            }

            JsonNode? parsed;
            try
            {
                parsed = JsonNode.Parse(text, documentOptions: new JsonDocumentOptions
                {
                    CommentHandling = JsonCommentHandling.Disallow,
                    AllowTrailingCommas = false
                });
            }
            catch (JsonException)
            {
                // kilo.jsonc may legitimately hold comments and trailing commas.
                parsed = JsonNode.Parse(text, documentOptions: new JsonDocumentOptions
                {
                    CommentHandling = JsonCommentHandling.Skip,
                    AllowTrailingCommas = true
                });
                lenient = true;
            }

            if (parsed is not JsonObject obj)
            {
                root = new JsonObject();
                error = $"{Path.GetFileName(path)} is not a JSON object; not touching it.";
                return false;
            }
            root = obj;
            return true;
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
        {
            root = new JsonObject();
            error = $"Could not read {Path.GetFileName(path)} ({SecretMask.Mask(ex.Message)}); not touching it.";
            return false;
        }
    }

    private Result Commit(string path, JsonObject root, JsonNode original, bool existed, bool lenient, string note,
                          YoloPlan? plan = null)
    {
        if (existed && JsonNode.DeepEquals(original, root))
            return new Result(true, false, note + " (Kilo config already up to date).");

        var json = root.ToJsonString(WriteOptions);

        // Ask Kilo itself before touching the user's file.
        var validation = "Kilo CLI not found; not validated by Kilo";
        if (_cli is not null)
        {
            var check = _cli.CheckConfig(json);

            // small_model is not in Kilo's newest published schema. If that is the only complaint,
            // drop it rather than refuse the whole update.
            if (check is { Ran: true, Valid: false } && check.Message.Contains("small_model", StringComparison.Ordinal)
                && root.Remove("small_model"))
            {
                json = root.ToJsonString(WriteOptions);
                check = _cli.CheckConfig(json);
                note += "; small_model left out (this Kilo does not accept it)";
            }

            if (check is { Ran: true, Valid: false })
                return new Result(false, false,
                    "Kilo rejected the updated config, so nothing was written: " + check.Message);

            validation = check.Ran ? "checked with kilo config check" : check.Message;
        }

        // Stash first, so a permission block is never replaced without a copy.
        if (plan?.StashToWrite is not null && AgentConfigFile.WriteStash(path, plan.StashToWrite) is { } stashError)
            return new Result(false, false,
                $"Could not save a copy of your permission settings ({SecretMask.Mask(stashError)}); the Kilo config was not changed.");

        try
        {
            string? backupNote = null;
            if (existed)
            {
                var backup = path + BackupSuffix;
                if (!File.Exists(backup))
                {
                    AtomicFile.Copy(path, backup, overwrite: false);
                    backupNote = $"original saved as {backup}";
                }
            }

            AtomicFile.WriteAllText(path, json + Environment.NewLine,
                                    existed ? path + PrevSuffix : null, out var previousError);
            if (plan?.DeleteStashAfterSave == true)
                AgentConfigFile.DeleteStash(path);

            var extras = new List<string> { validation };
            if (backupNote is not null) extras.Add(backupNote);
            if (previousError is not null)
                extras.Add($"the previous version could not be kept as {path + PrevSuffix} ({SecretMask.Mask(previousError)})");
            if (lenient) extras.Add("comments/trailing commas in the file were not kept (original is in the backup)");
            return new Result(true, true, $"{note} ({string.Join("; ", extras)}).");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return new Result(false, false, $"Failed to write {Path.GetFileName(path)}: {SecretMask.Mask(ex.Message)}");
        }
    }
}
