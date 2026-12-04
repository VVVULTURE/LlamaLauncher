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
    /// <summary>Outcome of a sync.</summary>
    /// <param name="Changed">opencode.json is now in the requested state (written, or it already was).</param>
    /// <param name="Message">What happened, for the log.</param>
    /// <param name="Wrote">The file was actually rewritten; false when it was already up to date.</param>
    public readonly record struct Result(bool Changed, string Message, bool Wrote = true);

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

        if (!AgentConfigFile.TryLoad(openCodePath, SchemaUrl, "opencode.json",
                out var rootObj, out var existed, out var hadComments, out var error))
            return new Result(false, error);

        var original = rootObj.DeepClone();
        var note = ApplyModel(rootObj, alias, displayName, context, host, port, existed, switchActiveModel, vision);
        var yolo = new YoloPlan();
        if (features is not null)
            note += "; " + ApplyFeatures(rootObj, features, openCodePath, yolo);

        return Save(openCodePath, rootObj, note, hadComments, yolo, existed ? original : null);
    }

    /// <summary>Applies only the MCP and LSP selections, leaving model settings untouched.</summary>
    public Result ApplyFeatures(string openCodePath, OpenCodeFeatures features)
    {
        if (string.IsNullOrWhiteSpace(openCodePath))
            return new Result(false, "OpenCode path not set; skipped.");

        if (!AgentConfigFile.TryLoad(openCodePath, SchemaUrl, "opencode.json",
                out var rootObj, out var existed, out var hadComments, out var error))
            return new Result(false, error);

        var original = rootObj.DeepClone();
        var yolo = new YoloPlan();
        var note = ApplyFeatures(rootObj, features, openCodePath, yolo);
        return Save(openCodePath, rootObj, note, hadComments, yolo, existed ? original : null);
    }

    /// <summary>
    /// Writes the stash YOLO needs first (so a permission policy is never replaced without a
    /// copy), then the file itself, then drops a stash that has been put back. When
    /// <paramref name="original"/> (the file as read) equals the result, nothing is written:
    /// a rewrite would only drop the file's comments and churn the .llamalauncher.prev backup.
    /// </summary>
    private static Result Save(string path, JsonObject rootObj, string note, bool hadComments, YoloPlan yolo,
                               JsonNode? original)
    {
        if (original is not null && yolo.StashToWrite is null && !yolo.DeleteStashAfterSave
            && JsonNode.DeepEquals(original, rootObj))
            return new Result(true, note + "; opencode.json already up to date, not rewritten.", Wrote: false);

        if (yolo.StashToWrite is not null && AgentConfigFile.WriteStash(path, yolo.StashToWrite) is { } stashError)
            return new Result(false,
                $"Could not save a copy of your permission settings ({stashError}); opencode.json was not changed.");

        if (!AgentConfigFile.TrySave(path, rootObj, "opencode.json", out var backupNote, out var error))
            return new Result(false, error);

        if (yolo.DeleteStashAfterSave)
            AgentConfigFile.DeleteStash(path);

        return new Result(true, note + backupNote + AgentConfigFile.CommentsNote(path, hadComments) + ".");
    }

    /// <summary>What ApplyYolo needs done around the save.</summary>
    private sealed class YoloPlan
    {
        public JsonObject? StashToWrite;
        public bool DeleteStashAfterSave;
    }

    /// <summary>Outcome of a GitHub server edit.</summary>
    /// <param name="Ok">opencode.json is in the requested state (written, or already was).</param>
    /// <param name="Changed">The file was actually modified.</param>
    public readonly record struct EditResult(bool Ok, bool Changed, string Message);

    /// <summary>
    /// Makes sure opencode.json has an enabled GitHub MCP server that reads its token from the
    /// GITHUB_PERSONAL_ACCESS_TOKEN environment variable. The token itself is never written.
    /// </summary>
    /// <param name="readOnly">True: GitHub's server offers its read tools only. False: read and write.
    /// Null: an existing entry's read-only setting is left as it is.</param>
    public EditResult ApplyGitHubAuth(string openCodePath, bool? readOnly = null) => EditGitHub(openCodePath, remove: false, readOnly);

    /// <summary>Removes the GitHub server entry, if it is exactly the one this app writes.</summary>
    public EditResult RemoveGitHubAuth(string openCodePath) => EditGitHub(openCodePath, remove: true, readOnly: null);

    private static EditResult EditGitHub(string openCodePath, bool remove, bool? readOnly)
    {
        if (string.IsNullOrWhiteSpace(openCodePath))
            return new EditResult(false, false, "OpenCode path not set; skipped.");

        if (!AgentConfigFile.TryLoad(openCodePath, SchemaUrl, "opencode.json",
                out var rootObj, out var existed, out var hadComments, out var error))
            return new EditResult(false, false, SecretMask.Mask(error));
        if (remove && !existed)
            return new EditResult(true, false, "No opencode.json yet, so there is no GitHub server to remove.");

        var original = rootObj.DeepClone();
        var note = remove ? GitHubMcp.Remove(rootObj) : GitHubMcp.Apply(rootObj, readOnly, out _);
        if (existed && JsonNode.DeepEquals(original, rootObj))
            return new EditResult(true, false, note + " (opencode.json already up to date).");

        // Same atomic write and .llamalauncher.bak / .prev backups as every other opencode.json change.
        if (!AgentConfigFile.TrySave(openCodePath, rootObj, "opencode.json", out var backupNote, out error))
            return new EditResult(false, false, SecretMask.Mask(error));

        return new EditResult(true, true,
            note + backupNote + AgentConfigFile.CommentsNote(openCodePath, hadComments) + ".");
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
            var targetKey = ResolveTargetProvider(providers, host, port);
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

    private static string ApplyFeatures(JsonObject rootObj, OpenCodeFeatures features, string path, YoloPlan yolo)
    {
        var mcpNote = ApplyMcp(rootObj, features);
        var lspNote = ApplyLsp(rootObj, features.EnableLsp);
        var yoloNote = ApplyYolo(rootObj, features.YoloDangerous, path, yolo);
        var pathNote = PathNote(features, path);
        return $"{mcpNote}; {lspNote}; {yoloNote}{pathNote}";
    }

    /// <summary>
    /// The stray-quote PATH warning (see <see cref="CommandLocator.PathQuoteProblems"/>) when a ticked
    /// server is started by a command and OpenCode runs on this PC (not inside WSL).
    /// </summary>
    private static string PathNote(OpenCodeFeatures features, string path)
    {
        if (KiloSyncService.RunsInWsl(path)) return string.Empty;
        var anyLocal = features.Catalog.Any(d => features.EnabledIds.Contains(d.Id)
                                                 && d.Transport == McpTransport.Local && d.Command.Count > 0);
        return anyLocal && CommandLocator.PathQuoteWarning() is { Length: > 0 } w ? "; " + w : string.Empty;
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
    /// On: replaces "permission" with the allow-everything block, first keeping whatever was
    /// there (or that nothing was) in a stash beside the file. Off: when "permission" is still
    /// exactly that block, puts the stashed policy back (or removes the block if there was
    /// none). A policy the user wrote while YOLO was on is never touched.
    /// </summary>
    private static string ApplyYolo(JsonObject rootObj, bool enable, string path, YoloPlan plan)
    {
        var yolo = BuildYoloPermission();
        var current = rootObj["permission"];
        var isYolo = current is not null && JsonNode.DeepEquals(current, yolo);

        if (enable)
        {
            if (isYolo)
                return "YOLO-DANGEROUS on (all tools allowed without asking)";

            // Keep what YOLO replaces. A newer stash always wins: it holds the policy that was
            // in force right before this switch-on.
            var stash = new JsonObject { ["hadPermission"] = current is not null };
            if (current is not null) stash["permission"] = current.DeepClone();
            plan.StashToWrite = stash;

            rootObj["permission"] = yolo;
            return current is null
                ? "YOLO-DANGEROUS on (all tools allowed without asking)"
                : "YOLO-DANGEROUS on (all tools allowed without asking; your permission block was saved and comes back when YOLO is turned off)";
        }

        if (isYolo)
        {
            plan.DeleteStashAfterSave = true;
            if (AgentConfigFile.TryReadStash(path, out var stash) && stash!["permission"] is JsonNode saved)
            {
                rootObj["permission"] = saved.DeepClone();
                return "YOLO-DANGEROUS off (your previous permission block restored)";
            }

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

    /// <summary>
    /// Finds the entry for <paramref name="def"/>: by key, or, for an entry the user added under
    /// another key, by its signature. A remote server matches an entry whose URL (or a command
    /// argument, for a bridge such as <c>npx mcp-remote https://...</c>) has the signature's host
    /// and path. A local server matches an entry whose command has an argument that is the
    /// signature itself: the whole argument, the last part of a path (<c>C:\tools\roslyn-mcp.exe</c>)
    /// or a scoped package (<c>@modelcontextprotocol/server-memory@latest</c>). Matching whole
    /// arguments rather than any substring keeps a server of yours whose URL or path merely
    /// contains the word (<c>internal.roslyn-tools.example.com</c>) from being switched on or off.
    /// </summary>
    internal static string? FindExisting(JsonObject container, McpServerDefinition def)
    {
        if (container[def.Id] is JsonObject)
            return def.Id;

        var signatures = new List<string> { def.Signature };
        signatures.AddRange(def.AlternateSignatures);

        foreach (var kv in container)
        {
            if (kv.Value is not JsonObject entry) continue;

            if (def.Transport == McpTransport.Remote &&
                entry["url"] is JsonValue url && url.TryGetValue<string>(out var u) &&
                signatures.Any(sig => UrlMatches(u, sig)))
                return kv.Key;

            if (entry["command"] is JsonArray command)
            {
                foreach (var part in command)
                {
                    if (part is not JsonValue v || !v.TryGetValue<string>(out var s)) continue;
                    var hit = def.Transport == McpTransport.Remote
                        ? signatures.Any(sig => UrlMatches(s, sig))
                        : signatures.Any(sig => CommandPartMatches(s, sig));
                    if (hit) return kv.Key;
                }
            }
        }

        return null;
    }

    /// <summary>
    /// True when <paramref name="text"/> is a URL on the signature's host whose path is the
    /// signature's path or below it. A signature may leave out the scheme ("mcp.context7.com").
    /// </summary>
    internal static bool UrlMatches(string text, string signature)
    {
        if (string.IsNullOrWhiteSpace(text) || string.IsNullOrWhiteSpace(signature)) return false;
        var sig = signature.Contains("://", StringComparison.Ordinal) ? signature : "https://" + signature;
        if (!Uri.TryCreate(text.Trim(), UriKind.Absolute, out var candidate) ||
            !Uri.TryCreate(sig, UriKind.Absolute, out var wanted))
            return false;
        if (!string.Equals(candidate.Host, wanted.Host, StringComparison.OrdinalIgnoreCase)) return false;

        var wantedPath = wanted.AbsolutePath.TrimEnd('/');
        if (wantedPath.Length == 0) return true;
        var path = candidate.AbsolutePath.TrimEnd('/');
        return path.Equals(wantedPath, StringComparison.OrdinalIgnoreCase)
               || path.StartsWith(wantedPath + "/", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// True when one command argument names the server: the argument itself, its last path
    /// segment, or that segment without its extension equals <paramref name="signature"/>, after
    /// dropping an npm-style version ("@playwright/mcp@latest" is "@playwright/mcp"). A
    /// scoped-package signature ("@azure/mcp") is compared with the whole argument.
    /// </summary>
    internal static bool CommandPartMatches(string part, string signature)
    {
        if (string.IsNullOrWhiteSpace(part) || string.IsNullOrWhiteSpace(signature)) return false;
        var token = part.Trim();
        var at = token.LastIndexOf('@');
        if (at > 0) token = token[..at]; // version suffix; a leading @ is a package scope

        if (token.Equals(signature, StringComparison.OrdinalIgnoreCase)) return true;

        // A scoped package or a path: compare the last segment ("server-memory", "roslyn-mcp.exe").
        var slash = token.LastIndexOfAny(['/', '\\']);
        var last = slash >= 0 ? token[(slash + 1)..] : token;
        if (last.Equals(signature, StringComparison.OrdinalIgnoreCase)) return true;
        if (token.EndsWith("/" + signature, StringComparison.OrdinalIgnoreCase)) return true;

        var dot = last.LastIndexOf('.');
        return dot > 0 && last[..dot].Equals(signature, StringComparison.OrdinalIgnoreCase);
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

    // ---- Provider helpers --------------------------------------------------

    /// <summary>
    /// Prefer the app's own provider. Otherwise reuse a single existing provider only when it
    /// is an OpenAI-compatible one already pointing at this llama-server (a provider the user
    /// set up by hand for it); never a cloud provider such as anthropic or openrouter, which
    /// would route the local model through that provider's endpoint and credentials.
    /// Anything else gets the app's own provider.
    /// </summary>
    private static string ResolveTargetProvider(JsonObject providers, string host, int port)
    {
        if (providers[ProviderId] is JsonObject)
            return ProviderId;

        string? match = null;
        var count = 0;
        foreach (var p in providers)
        {
            if (p.Value is not JsonObject provider || !PointsAtServer(provider, host, port)) continue;
            match = p.Key;
            count++;
        }
        return count == 1 && match is not null ? match : ProviderId;
    }

    /// <summary>True for an "@ai-sdk/openai-compatible" provider whose baseURL is this server.</summary>
    private static bool PointsAtServer(JsonObject provider, string host, int port)
    {
        if (provider["npm"] is not JsonValue npm || !npm.TryGetValue<string>(out var package) ||
            !string.Equals(package, "@ai-sdk/openai-compatible", StringComparison.OrdinalIgnoreCase))
            return false;
        if (provider["options"] is not JsonObject options || options["baseURL"] is not JsonValue url ||
            !url.TryGetValue<string>(out var baseUrl) || !Uri.TryCreate(baseUrl, UriKind.Absolute, out var uri))
            return false;
        if (uri.Port != port) return false;

        var clientHost = string.IsNullOrWhiteSpace(host) || host == "0.0.0.0" ? "127.0.0.1" : host.Trim();
        return uri.IsLoopback && IsLoopbackName(clientHost)
               || string.Equals(uri.Host, clientHost, StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsLoopbackName(string host)
        => host is "127.0.0.1" or "localhost" or "::1" or "[::1]";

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
