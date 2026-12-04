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

    /// <param name="cli">Validates candidates with Kilo itself; null skips that check.</param>
    public KiloSyncService(KiloCli? cli = null) => _cli = cli;

    // ---- Where the config lives ----------------------------------------------------

    /// <summary>
    /// The file Kilo reads that LlamaLauncher should edit. Follows Kilo's own lookup (verified on
    /// 7.8.40 via its <c>/config/sources</c> API): <c>KILO_CONFIG_DIR</c> is an extra directory
    /// loaded after the global one, so it wins when set; otherwise the global directory is
    /// <c>$XDG_CONFIG_HOME/kilo</c> or <c>~/.config/kilo</c>. In a directory an existing
    /// <c>kilo.json</c> is preferred (it loads after <c>kilo.jsonc</c>), then <c>kilo.jsonc</c>;
    /// a new file is created as <c>kilo.json</c>.
    /// </summary>
    public static string DefaultConfigPath()
    {
        var dir = Environment.GetEnvironmentVariable("KILO_CONFIG_DIR");
        if (string.IsNullOrWhiteSpace(dir))
        {
            var xdg = Environment.GetEnvironmentVariable("XDG_CONFIG_HOME");
            var baseDir = !string.IsNullOrWhiteSpace(xdg)
                ? xdg
                : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".config");
            dir = Path.Combine(baseDir, "kilo");
        }
        return PickFile(dir.Trim());
    }

    internal static string PickFile(string dir)
    {
        var json = Path.Combine(dir, "kilo.json");
        if (File.Exists(json)) return json;
        var jsonc = Path.Combine(dir, "kilo.jsonc");
        if (File.Exists(jsonc)) return jsonc;
        return json;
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
            note += "; " + ApplyFeatures(root, features, configPath, plan);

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
        var note = ApplyFeatures(root, features, configPath, plan);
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
        var note = remove ? GitHubMcp.Remove(root) : GitHubMcp.Apply(root, readOnly, out _);
        return Commit(configPath, root, original, existed, lenient, note);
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

        // 3) Point Kilo at this model.
        var activeNote = string.Empty;
        if (switchActiveModel && foundProvider is not null)
        {
            var qualified = $"{foundProvider}/{alias}";
            root["model"] = qualified;
            root["small_model"] = qualified;
            activeNote = $"; active model -> {qualified}";
        }

        var verb = created ? (fileExisted ? "Added" : "Created Kilo config and added") : "Updated";
        var visionNote = vision switch
        {
            true => "; image input on",
            false => "; image input off",
            null => string.Empty
        };
        var urlNote = string.Join("", urlNotes.Where(n => n.Length > 0).Select(n => "; " + n));
        note = $"{verb} \"{alias}\" (context {context}){visionNote}{activeNote}{urlNote}";
        return true;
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
            ["apiKey"] = "local"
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
                    File.Copy(path, backup, overwrite: false);
                    backupNote = $"original saved as {backup}";
                }
            }

            AtomicFile.WriteAllText(path, json + Environment.NewLine,
                                    existed ? path + PrevSuffix : null);
            if (plan?.DeleteStashAfterSave == true)
                AgentConfigFile.DeleteStash(path);

            var extras = new List<string> { validation };
            if (backupNote is not null) extras.Add(backupNote);
            if (lenient) extras.Add("comments/trailing commas in the file were not kept (original is in the backup)");
            return new Result(true, true, $"{note} ({string.Join("; ", extras)}).");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return new Result(false, false, $"Failed to write {Path.GetFileName(path)}: {SecretMask.Mask(ex.Message)}");
        }
    }
}
