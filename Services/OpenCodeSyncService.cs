using System.IO;
using System.Text.Json;
using System.Text.Json.Nodes;
using LlamaLauncher.Models;

namespace LlamaLauncher.Services;

/// <summary>What LlamaLauncher turns on in OpenCode besides the model itself.</summary>
/// <param name="Catalog">Every MCP server the launcher manages.</param>
/// <param name="EnabledIds">Catalog ids to enable; the rest are disabled (never deleted).</param>
/// <param name="EnableLsp">Turn on OpenCode's built-in LSP servers (C# included).</param>
/// <param name="YoloDangerous">
/// Write a "permission" block that allows every tool without prompting. When false, that
/// block is removed again, but only if it is still exactly the YOLO block.
/// </param>
public sealed record OpenCodeFeatures(
    IReadOnlyList<McpServerDefinition> Catalog,
    IReadOnlySet<string> EnabledIds,
    bool EnableLsp,
    bool YoloDangerous = false);

/// <summary>
/// Keeps an OpenCode config (opencode.json) configured for the loaded model and the
/// selected agent tools. Model sync updates or creates the provider model entry and makes
/// it active. Feature sync enables or disables curated MCP servers and writes the LSP
/// block. Entries the user already configured are only toggled, never rewritten.
/// </summary>
public sealed class OpenCodeSyncService
{
    public readonly record struct Result(bool Changed, string Message);

    private const string ProviderId = "llama-local";
    private const string SchemaUrl = "https://opencode.ai/config.json";

    /// <summary>Sensible max output tokens for a freshly created model entry.</summary>
    private static int DefaultOutput(int context) => Math.Clamp(context / 4, 4096, 32768);

    /// <summary>
    /// Ensures opencode.json describes <paramref name="alias"/> (creating the file,
    /// provider, and model entry if needed), sets its context, makes it the active
    /// model when <paramref name="switchActiveModel"/> is true, and applies
    /// <paramref name="features"/> when given. One read, one write.
    /// <paramref name="vision"/> says whether the model accepts images (llama-server was
    /// started with a vision projector): true sets <c>attachment</c> and adds "image" to
    /// <c>modalities.input</c>, false turns those off again if present, null leaves them alone.
    /// OpenCode only sends images to custom models whose entry declares image input.
    /// </summary>
    public Result Sync(string openCodePath, string alias, string displayName, int context,
                       string host, int port, OpenCodeFeatures? features = null,
                       bool switchActiveModel = true, bool? vision = null)
    {
        if (string.IsNullOrWhiteSpace(openCodePath))
            return new Result(false, "OpenCode path not set; skipped.");
        if (string.IsNullOrWhiteSpace(alias))
            return new Result(false, "Model has no alias; cannot configure an OpenCode model entry.");

        if (!TryLoad(openCodePath, out var rootObj, out var existed, out var error))
            return new Result(false, error);

        var note = ApplyModel(rootObj, alias, displayName, context, host, port, existed, switchActiveModel, vision);
        if (features is not null)
            note += "; " + ApplyFeatures(rootObj, features);

        return TrySave(openCodePath, rootObj, out error)
            ? new Result(true, note + ".")
            : new Result(false, error);
    }

    /// <summary>Applies only the MCP and LSP selections, leaving model settings untouched.</summary>
    public Result ApplyFeatures(string openCodePath, OpenCodeFeatures features)
    {
        if (string.IsNullOrWhiteSpace(openCodePath))
            return new Result(false, "OpenCode path not set; skipped.");

        if (!TryLoad(openCodePath, out var rootObj, out _, out var error))
            return new Result(false, error);

        var note = ApplyFeatures(rootObj, features);

        return TrySave(openCodePath, rootObj, out error)
            ? new Result(true, note + ".")
            : new Result(false, error);
    }

    /// <summary>
    /// Makes sure opencode.json has an enabled GitHub MCP server that reads its token from the
    /// GITHUB_PERSONAL_ACCESS_TOKEN environment variable. The token itself is never written.
    /// </summary>
    public Result ApplyGitHubAuth(string openCodePath) => EditGitHub(openCodePath, remove: false);

    /// <summary>Removes the GitHub server entry, if it is exactly the one this app writes.</summary>
    public Result RemoveGitHubAuth(string openCodePath) => EditGitHub(openCodePath, remove: true);

    private Result EditGitHub(string openCodePath, bool remove)
    {
        if (string.IsNullOrWhiteSpace(openCodePath))
            return new Result(false, "OpenCode path not set; skipped.");

        if (!TryLoad(openCodePath, out var rootObj, out var existed, out var error))
            return new Result(false, error);
        if (remove && !existed)
            return new Result(false, "No opencode.json yet, so there is no GitHub server to remove.");

        var original = rootObj.DeepClone();
        var note = remove ? GitHubMcp.Remove(rootObj) : GitHubMcp.Apply(rootObj, out _);
        if (existed && JsonNode.DeepEquals(original, rootObj))
            return new Result(false, note + " (opencode.json already up to date).");

        // Keep the original once, like the Kilo and Claude Code writers do.
        if (existed)
        {
            var backup = openCodePath + ".llamalauncher.bak";
            try { if (!File.Exists(backup)) File.Copy(openCodePath, backup, overwrite: false); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return new Result(false, $"Could not back up opencode.json, so it was not changed: {SecretMask.Mask(ex.Message)}");
            }
        }

        return TrySave(openCodePath, rootObj, out error)
            ? new Result(true, note + ".")
            : new Result(false, error);
    }

    // ---- Model -------------------------------------------------------------

    private static string ApplyModel(JsonObject rootObj, string alias, string displayName, int context,
                                     string host, int port, bool fileExisted, bool switchActiveModel,
                                     bool? vision)
    {
        if (rootObj["provider"] is not JsonObject providers)
        {
            providers = new JsonObject();
            rootObj["provider"] = providers;
        }

        // 1) Update every existing entry that already matches the alias.
        var updated = 0;
        string? foundProvider = null;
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
                limit["output"] = DefaultOutput(context);

            // Several profiles can share one alias (e.g. 128K and 256K variants of a model),
            // and OpenCode shows this name in its UI, so it must follow the profile just
            // launched; otherwise it keeps naming whichever profile created the entry.
            if (!string.IsNullOrWhiteSpace(displayName))
                model["name"] = displayName;

            ApplyVision(model, vision);

            foundProvider ??= provider.Key;
            updated++;
        }

        // 2) If nothing matched, create the entry under a target provider.
        var created = false;
        if (updated == 0)
        {
            var targetKey = ResolveTargetProvider(providers);
            if (providers[targetKey] is not JsonObject targetProvider)
            {
                targetProvider = NewProvider(host, port);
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
                ["supportsToolCalls"] = true,
                ["limit"] = new JsonObject { ["context"] = context, ["output"] = DefaultOutput(context) }
            };
            ApplyVision(newModel, vision);
            targetModels[alias] = newModel;

            foundProvider = targetKey;
            created = true;
        }

        // 3) Point OpenCode at this model.
        var activeNote = string.Empty;
        if (switchActiveModel && foundProvider is not null)
        {
            var qualified = $"{foundProvider}/{alias}";
            rootObj["model"] = qualified;
            rootObj["small_model"] = qualified;
            activeNote = $"; active model -> {qualified}";
        }

        var verb = created ? (fileExisted ? "Added" : "Created opencode.json and added") : "Updated";
        var visionNote = vision switch
        {
            true => "; image input on",
            false => "; image input off",
            null => string.Empty
        };
        return $"{verb} \"{alias}\" (context {context}){visionNote}{activeNote}";
    }

    /// <summary>
    /// Declares (or withdraws) image input on one model entry. Turning it on sets
    /// <c>attachment: true</c> and makes <c>modalities.input</c> contain "text" and "image",
    /// keeping any other modalities the user listed. Turning it off only edits keys that are
    /// already there, so text-only entries stay as they were.
    /// </summary>
    internal static void ApplyVision(JsonObject model, bool? vision)
    {
        if (vision is null) return;

        if (vision.Value)
        {
            model["attachment"] = true;
            if (model["modalities"] is not JsonObject modalities)
            {
                modalities = new JsonObject();
                model["modalities"] = modalities;
            }
            if (modalities["input"] is not JsonArray input)
            {
                input = new JsonArray();
                modalities["input"] = input;
            }
            // Cast to JsonNode: the generic JsonArray.Add<string> makes nodes that throw
            // when saved with custom JsonSerializerOptions (see BuildEntry).
            foreach (var kind in new[] { "text", "image" })
                if (!ContainsString(input, kind))
                    input.Add((JsonNode?)kind);
            if (modalities["output"] is not JsonArray)
                modalities["output"] = new JsonArray((JsonNode?)"text");
        }
        else
        {
            if (model.ContainsKey("attachment"))
                model["attachment"] = false;
            if (model["modalities"] is JsonObject modalities && modalities["input"] is JsonArray input)
            {
                for (var i = input.Count - 1; i >= 0; i--)
                    if (IsString(input[i], "image"))
                        input.RemoveAt(i);
                if (!ContainsString(input, "text"))
                    input.Insert(0, (JsonNode?)"text");
            }
        }
    }

    private static bool ContainsString(JsonArray array, string value) =>
        array.Any(node => IsString(node, value));

    private static bool IsString(JsonNode? node, string value) =>
        node is JsonValue v && v.TryGetValue<string>(out var s) &&
        string.Equals(s, value, StringComparison.OrdinalIgnoreCase);

    // ---- Features (MCP + LSP) ----------------------------------------------

    private static string ApplyFeatures(JsonObject rootObj, OpenCodeFeatures features)
    {
        var mcpNote = ApplyMcp(rootObj, features);
        var lspNote = ApplyLsp(rootObj, features.EnableLsp);
        var yoloNote = ApplyYolo(rootObj, features.YoloDangerous);
        return $"{mcpNote}; {lspNote}; {yoloNote}";
    }

    // ---- YOLO-DANGEROUS permissions -----------------------------------------

    /// <summary>Permission keys allowed in YOLO mode, in the order they are written.</summary>
    private static readonly string[] YoloPermissionKeys =
    [
        "*", "read", "edit", "glob", "grep", "bash", "task", "todowrite", "skill", "lsp",
        "question", "webfetch", "websearch", "external_directory", "doom_loop"
    ];

    /// <summary>Builds the permission block that allows every tool without asking.</summary>
    private static JsonObject BuildYoloPermission()
    {
        var permission = new JsonObject();
        foreach (var key in YoloPermissionKeys)
            permission[key] = "allow";
        return permission;
    }

    /// <summary>
    /// On: replaces "permission" with the allow-everything block. Off: removes "permission"
    /// only when it is exactly that block, so a policy the user wrote by hand is kept.
    /// </summary>
    private static string ApplyYolo(JsonObject rootObj, bool enable)
    {
        var yolo = BuildYoloPermission();

        if (enable)
        {
            rootObj["permission"] = yolo;
            return "YOLO-DANGEROUS on (all tools allowed without asking)";
        }

        if (rootObj["permission"] is JsonNode current && JsonNode.DeepEquals(current, yolo))
        {
            rootObj.Remove("permission");
            return "YOLO-DANGEROUS off (permission block removed)";
        }

        return rootObj.ContainsKey("permission")
            ? "YOLO-DANGEROUS off (your own permission block left as is)"
            : "YOLO-DANGEROUS off";
    }

    /// <summary>
    /// OpenCode disables every LSP server when "lsp" is absent. Enabling writes an object
    /// (keeps all built-ins on, including csharp) and clears a csharp "disabled" flag while
    /// preserving other per-server overrides. Disabling writes false.
    /// </summary>
    private static string ApplyLsp(JsonObject rootObj, bool enable)
    {
        if (!enable)
        {
            rootObj["lsp"] = false;
            return "LSP off";
        }

        if (rootObj["lsp"] is JsonObject lsp)
        {
            if (lsp["csharp"] is JsonObject csharp && csharp.ContainsKey("disabled"))
            {
                csharp.Remove("disabled");
                // An override with neither a command nor a disabled flag is not a valid
                // entry, so drop it when nothing else remains.
                if (csharp.Count == 0)
                    lsp.Remove("csharp");
            }
        }
        else
        {
            // Covers missing, false, and true: an empty object keeps every built-in on.
            rootObj["lsp"] = new JsonObject();
        }

        return "LSP on (C# via the built-in csharp server)";
    }

    private static string ApplyMcp(JsonObject rootObj, OpenCodeFeatures features)
        => ApplyMcp(rootObj, features.Catalog, features.EnabledIds);

    /// <summary>
    /// Shared with <see cref="KiloSyncService"/>: Kilo reads the same flat <c>mcp.&lt;name&gt;</c>
    /// and <c>mcp.servers.&lt;name&gt;</c> layouts (verified against Kilo 7.8.40).
    /// </summary>
    internal static string ApplyMcp(JsonObject rootObj, IReadOnlyList<McpServerDefinition> catalog,
                                    IReadOnlySet<string> enabledIds)
    {
        if (rootObj["mcp"] is not JsonObject mcp)
        {
            mcp = new JsonObject();
            rootObj["mcp"] = mcp;
        }

        // Newer OpenCode nests servers under mcp.servers and uses "disabled" instead of
        // "enabled". Follow whichever layout the file already uses; default to the flat one.
        var isV2 = mcp["servers"] is JsonObject;
        var container = isV2 ? mcp["servers"]!.AsObject() : mcp;

        int added = 0, enabled = 0, disabled = 0;
        foreach (var def in catalog)
        {
            var want = enabledIds.Contains(def.Id);
            var existingKey = FindExisting(container, def);

            if (existingKey is null)
            {
                if (!want) continue; // don't add clutter for servers the user didn't pick
                container[def.Id] = BuildEntry(def, isV2);
                added++;
                continue;
            }

            if (container[existingKey] is not JsonObject entry) continue;

            if (isV2)
            {
                if (want) entry.Remove("disabled");
                else entry["disabled"] = true;
            }
            else
            {
                entry["enabled"] = want;
            }

            if (want) enabled++;
            else disabled++;
        }

        return $"MCP: {added} added, {enabled} enabled, {disabled} disabled";
    }

    /// <summary>Finds the entry for <paramref name="def"/> by key, or by its signature in command/url.</summary>
    internal static string? FindExisting(JsonObject container, McpServerDefinition def)
    {
        if (container[def.Id] is JsonObject)
            return def.Id;

        foreach (var kv in container)
        {
            if (kv.Value is not JsonObject entry) continue;

            if (entry["url"] is JsonValue url &&
                url.TryGetValue<string>(out var u) &&
                u.Contains(def.Signature, StringComparison.OrdinalIgnoreCase))
                return kv.Key;

            if (entry["command"] is JsonArray command)
            {
                foreach (var part in command)
                {
                    if (part is JsonValue v &&
                        v.TryGetValue<string>(out var s) &&
                        s.Contains(def.Signature, StringComparison.OrdinalIgnoreCase))
                        return kv.Key;
                }
            }
        }

        return null;
    }

    /// <summary>Creates a schema-valid entry. The flat schema is strict, so only known keys are written.</summary>
    private static JsonObject BuildEntry(McpServerDefinition def, bool isV2)
    {
        var entry = new JsonObject();

        if (def.Transport == McpTransport.Local)
        {
            entry["type"] = "local";
            // Cast to JsonNode so the non-generic Add is used. JsonArray.Add<string>
            // wraps the value in a serializer-backed node that throws when written with
            // custom JsonSerializerOptions ("must specify a TypeInfoResolver").
            var command = new JsonArray();
            foreach (var part in def.Command) command.Add((JsonNode?)part);
            entry["command"] = command;

            if (def.Environment.Count > 0)
            {
                var env = new JsonObject();
                foreach (var kv in def.Environment) env[kv.Key] = kv.Value;
                entry["environment"] = env;
            }
        }
        else
        {
            entry["type"] = "remote";
            entry["url"] = def.Url;

            if (def.Headers.Count > 0)
            {
                var headers = new JsonObject();
                foreach (var kv in def.Headers) headers[kv.Key] = kv.Value;
                entry["headers"] = headers;
            }

            if (def.DisableOAuth)
                entry["oauth"] = false;
        }

        // The flat layout uses "enabled" and supports "timeout"; the V2 layout has
        // neither (servers connect unless "disabled"), so only write them for flat.
        if (!isV2)
        {
            entry["enabled"] = true;
            if (def.TimeoutMs is int timeout)
                entry["timeout"] = timeout;
        }

        return entry;
    }

    // ---- File I/O ----------------------------------------------------------

    private static bool TryLoad(string path, out JsonObject rootObj, out bool existed, out string error)
    {
        error = string.Empty;
        existed = File.Exists(path);

        if (!existed)
        {
            rootObj = new JsonObject { ["$schema"] = SchemaUrl };
            return true;
        }

        try
        {
            var text = File.ReadAllText(path);
            var docOptions = new JsonDocumentOptions
            {
                AllowTrailingCommas = true,
                CommentHandling = JsonCommentHandling.Skip
            };
            var parsed = string.IsNullOrWhiteSpace(text) ? null : JsonNode.Parse(text, documentOptions: docOptions);
            if (parsed is not null and not JsonObject)
            {
                // An array or scalar root is not an OpenCode config we understand. Refuse rather
                // than replace the user's file with a fresh object (mirrors ClaudeCodeSyncService).
                rootObj = new JsonObject();
                error = "opencode.json is not a JSON object; not touching it.";
                return false;
            }
            rootObj = parsed as JsonObject ?? new JsonObject { ["$schema"] = SchemaUrl };
            return true;
        }
        catch (Exception ex)
        {
            rootObj = new JsonObject();
            error = $"Failed to parse opencode.json: {ex.Message}";
            return false;
        }
    }

    private static bool TrySave(string path, JsonObject rootObj, out string error)
    {
        error = string.Empty;
        try
        {
            var dir = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(dir))
                Directory.CreateDirectory(dir);
            var writeOptions = new JsonSerializerOptions { WriteIndented = true };
            // Temp file + rename, so a crash mid-write can never leave a truncated opencode.json.
            AtomicFile.WriteAllText(path, rootObj.ToJsonString(writeOptions) + System.Environment.NewLine);
            return true;
        }
        catch (Exception ex)
        {
            error = $"Failed to write opencode.json: {ex.Message}";
            return false;
        }
    }

    // ---- Provider helpers --------------------------------------------------

    /// <summary>Prefer the app's own provider, else a single existing provider, else create ours.</summary>
    private static string ResolveTargetProvider(JsonObject providers)
    {
        if (providers[ProviderId] is JsonObject)
            return ProviderId;

        string? only = null;
        var count = 0;
        foreach (var p in providers)
        {
            if (p.Value is JsonObject) { only = p.Key; count++; }
        }
        return count == 1 && only is not null ? only : ProviderId;
    }

    private static JsonObject NewProvider(string host, int port)
    {
        var clientHost = string.IsNullOrWhiteSpace(host) || host == "0.0.0.0" ? "127.0.0.1" : host;
        return new JsonObject
        {
            ["npm"] = "@ai-sdk/openai-compatible",
            ["name"] = "llama.cpp (LlamaLauncher)",
            ["options"] = new JsonObject
            {
                ["baseURL"] = $"http://{clientHost}:{port}/v1",
                ["apiKey"] = "local"
            },
            ["models"] = new JsonObject()
        };
    }
}
