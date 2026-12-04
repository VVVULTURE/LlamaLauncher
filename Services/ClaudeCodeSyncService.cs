using System.IO;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace LlamaLauncher.Services;

/// <summary>
/// Points a local Claude Code install at the loaded llama-server model by writing the
/// "env" block of a Claude Code settings.json (user scope: ~/.claude/settings.json).
/// llama-server speaks the Anthropic Messages API natively, so no proxy is needed.
/// <para>
/// Only the keys in <see cref="ManagedEnvKeys"/> are written or removed; every other
/// setting in the file is kept as is. <see cref="Restore"/> removes those keys again so
/// Claude Code goes back to Anthropic's servers. Writes are atomic and the original file is
/// kept as settings.json.llamalauncher.bak (see <see cref="AgentConfigFile"/>).
/// </para>
/// </summary>
public sealed class ClaudeCodeSyncService
{
    /// <summary>Outcome of a sync or restore.</summary>
    /// <param name="Changed">The file is now in the requested state (written, or it already was).</param>
    /// <param name="Message">What happened, for the log.</param>
    /// <param name="Wrote">The file was actually rewritten; false when it was already up to date.</param>
    public readonly record struct Result(bool Changed, string Message, bool Wrote = true);

    private const string SchemaUrl = "https://json.schemastore.org/claude-code-settings.json";
    private const string Label = "Claude Code settings";

    // Claude Code's documented env vars (code.claude.com/docs/en/env-vars).
    private const string BaseUrl = "ANTHROPIC_BASE_URL";
    private const string AuthToken = "ANTHROPIC_AUTH_TOKEN";
    private const string Model = "ANTHROPIC_MODEL";
    private const string OpusModel = "ANTHROPIC_DEFAULT_OPUS_MODEL";
    private const string SonnetModel = "ANTHROPIC_DEFAULT_SONNET_MODEL";
    private const string HaikuModel = "ANTHROPIC_DEFAULT_HAIKU_MODEL";
    private const string MaxContext = "CLAUDE_CODE_MAX_CONTEXT_TOKENS";
    private const string AutoCompactWindow = "CLAUDE_CODE_AUTO_COMPACT_WINDOW";
    private const string MaxOutput = "CLAUDE_CODE_MAX_OUTPUT_TOKENS";

    /// <summary>Every env key this service owns. Restore removes exactly these.</summary>
    public static readonly IReadOnlyList<string> ManagedEnvKeys =
    [
        BaseUrl, AuthToken, Model, OpusModel, SonnetModel, HaikuModel,
        MaxContext, AutoCompactWindow, MaxOutput
    ];

    /// <summary>Claude Code accepts an auto-compact window only in this range.</summary>
    private const int AutoCompactMin = 100_000;
    private const int AutoCompactMax = 1_000_000;

    private const string BypassMode = "bypassPermissions";

    /// <summary>Same per-response output ceiling the OpenCode sync uses.</summary>
    public static int DefaultOutput(int context) => Math.Clamp(context / 4, 4096, 32768);

    /// <summary>The user-scope settings file on this machine: %USERPROFILE%\.claude\settings.json.</summary>
    public static string DefaultSettingsPath()
        => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
                        ".claude", "settings.json");

    /// <summary>
    /// Writes the env block for <paramref name="alias"/> with a <paramref name="context"/>-token
    /// window served at <paramref name="host"/>:<paramref name="port"/>, and applies or
    /// removes YOLO-DANGEROUS (bypassPermissions). One read, one write.
    /// </summary>
    public Result Sync(string settingsPath, string alias, int context, string host, int port,
                       bool yoloDangerous)
    {
        if (string.IsNullOrWhiteSpace(settingsPath))
            return new Result(false, "Claude Code settings path not set; skipped.");
        if (string.IsNullOrWhiteSpace(alias))
            return new Result(false, "Model has no alias; Claude Code needs it as the model name.");
        if (context <= 0)
            return new Result(false, "Profile has no context size; Claude Code needs the window size.");

        if (!AgentConfigFile.TryLoad(settingsPath, SchemaUrl, Label,
                out var rootObj, out var existed, out var hadComments, out var error))
            return new Result(false, error);

        var original = rootObj.DeepClone();
        if (rootObj["env"] is not JsonObject env)
        {
            env = new JsonObject();
            rootObj["env"] = env;
        }

        var clientHost = string.IsNullOrWhiteSpace(host) || host == "0.0.0.0" ? "127.0.0.1" : host.Trim();
        var output = DefaultOutput(context);

        // Claude Code appends /v1/messages itself, so the base URL is the server root.
        env[BaseUrl] = $"http://{clientHost}:{port}";
        // Any non-empty token works; llama-server ignores it unless started with --api-key.
        env[AuthToken] = "local";

        // Route the main model and every tier alias (subagents, background calls) locally.
        env[Model] = alias;
        env[OpusModel] = alias;
        env[SonnetModel] = alias;
        env[HaikuModel] = alias;

        // The real window, so auto-compaction and the status line use the loaded -c value
        // instead of the 200K default Claude Code assumes for an unknown model id.
        env[MaxContext] = context.ToString(System.Globalization.CultureInfo.InvariantCulture);
        if (context >= AutoCompactMin)
            env[AutoCompactWindow] = Math.Min(context, AutoCompactMax)
                .ToString(System.Globalization.CultureInfo.InvariantCulture);
        else
            env.Remove(AutoCompactWindow); // below 100K it would clamp UP to 100K and overflow
        env[MaxOutput] = output.ToString(System.Globalization.CultureInfo.InvariantCulture);

        var plan = new YoloPlan();
        var yoloNote = ApplyYolo(rootObj, yoloDangerous, settingsPath, plan);

        var aliasWarning = alias.StartsWith("claude-", StringComparison.OrdinalIgnoreCase)
            ? ". WARNING: Claude Code ignores the context override for aliases starting " +
              "with \"claude-\"; rename the profile alias"
            : string.Empty;

        // Nothing to change: don't rewrite the file (that would drop its comments and churn
        // the .llamalauncher.prev backup on every load).
        if (existed && plan.StashToWrite is null && !plan.DeleteStashAfterSave && JsonNode.DeepEquals(original, rootObj))
            return new Result(true,
                $"Claude Code settings already point at \"{alias}\" at http://{clientHost}:{port}, " +
                $"context {context}, max output {output}; {yoloNote}; file not rewritten{aliasWarning}.",
                Wrote: false);

        if (!Save(settingsPath, rootObj, plan, out var backupNote, out error))
            return new Result(false, error);

        var verb = existed ? "Updated" : "Created";
        var note = $"{verb} Claude Code settings: model \"{alias}\" at http://{clientHost}:{port}, " +
                   $"context {context}, max output {output}; {yoloNote}{aliasWarning}";
        return new Result(true, note + backupNote + AgentConfigFile.CommentsNote(settingsPath, hadComments) + ".");
    }

    /// <summary>
    /// Removes every managed env key and LlamaLauncher's bypassPermissions mode, so Claude
    /// Code uses Anthropic's servers and your normal login again.
    /// </summary>
    public Result Restore(string settingsPath)
    {
        if (string.IsNullOrWhiteSpace(settingsPath))
            return new Result(false, "Claude Code settings path not set; nothing to restore.");
        if (!File.Exists(settingsPath))
            return new Result(false, $"{settingsPath} does not exist; nothing to restore.");

        if (!AgentConfigFile.TryLoad(settingsPath, SchemaUrl, Label,
                out var rootObj, out _, out var hadComments, out var error))
            return new Result(false, error);

        var removed = 0;
        if (rootObj["env"] is JsonObject env)
        {
            foreach (var key in ManagedEnvKeys)
                if (env.Remove(key)) removed++;
            if (env.Count == 0)
                rootObj.Remove("env");
        }

        var plan = new YoloPlan();
        var yoloNote = ApplyYolo(rootObj, enable: false, settingsPath, plan);

        if (removed == 0 && !plan.DeleteStashAfterSave)
            return new Result(false, "Claude Code was not pointed at a local model; nothing to restore.");

        if (!Save(settingsPath, rootObj, plan, out _, out error))
            return new Result(false, error);

        var backup = settingsPath + AgentConfigFile.PristineSuffix;
        var backupNote = File.Exists(backup) ? $"; your original file is still at {backup}" : string.Empty;
        return new Result(true,
            $"Restored Claude Code to Anthropic: removed {removed} local-model setting(s); {yoloNote}{backupNote}" +
            AgentConfigFile.CommentsNote(settingsPath, hadComments) + ".");
    }

    // ---- YOLO-DANGEROUS ----------------------------------------------------

    private const string SkipPromptKey = "skipDangerousModePermissionPrompt";

    /// <summary>What ApplyYolo needs done around the save.</summary>
    private sealed class YoloPlan
    {
        public JsonObject? StashToWrite;
        public bool DeleteStashAfterSave;
    }

    /// <summary>
    /// On: permissions.defaultMode = bypassPermissions (every tool runs without asking) and
    /// skips the startup confirmation, first stashing the values it replaces beside the file.
    /// Off: when the mode is still bypassPermissions, puts the stashed values back (or removes
    /// both keys when there is no stash), so a mode you chose yourself (acceptEdits, plan...)
    /// survives a YOLO on/off round trip. A bypassPermissions mode that was already in the
    /// file before LlamaLauncher first edited it is yours, not LlamaLauncher's, and is left on.
    /// </summary>
    private static string ApplyYolo(JsonObject rootObj, bool enable, string path, YoloPlan plan)
    {
        var perms = rootObj["permissions"] as JsonObject;
        var isBypass = IsBypass(rootObj);

        if (enable)
        {
            if (!isBypass)
            {
                var stash = new JsonObject();
                if (perms?["defaultMode"] is JsonNode oldMode) stash["defaultMode"] = oldMode.DeepClone();
                if (rootObj[SkipPromptKey] is JsonNode oldSkip) stash[SkipPromptKey] = oldSkip.DeepClone();
                plan.StashToWrite = stash;
            }

            if (perms is null)
            {
                perms = new JsonObject();
                rootObj["permissions"] = perms;
            }
            perms["defaultMode"] = BypassMode;
            rootObj[SkipPromptKey] = true;
            return "YOLO-DANGEROUS on (bypassPermissions)";
        }

        if (!isBypass)
            return "YOLO-DANGEROUS off";

        // The stash is written every time LlamaLauncher switches YOLO on, so it is the proof
        // that the bypass mode is LlamaLauncher's. Without one, the mode is either yours (it
        // was in the file before LlamaLauncher edited it) or from a version older than the stash.
        AgentConfigFile.TryReadStash(path, out var saved);
        if (saved is null && WasInOriginalFile(path))
            return "YOLO-DANGEROUS off; your own bypassPermissions mode (in this file before LlamaLauncher " +
                   "edited it) was left on";

        plan.DeleteStashAfterSave = true;

        if (saved?["defaultMode"] is JsonNode restoredMode)
            perms!["defaultMode"] = restoredMode.DeepClone();
        else
            perms!.Remove("defaultMode");
        if (perms.Count == 0)
            rootObj.Remove("permissions");

        if (saved?[SkipPromptKey] is JsonNode restoredSkip)
            rootObj[SkipPromptKey] = restoredSkip.DeepClone();
        else
            rootObj.Remove(SkipPromptKey);

        return saved is not null && saved.Count > 0
            ? "YOLO-DANGEROUS off (your previous permission mode restored)"
            : "YOLO-DANGEROUS off (bypassPermissions removed)";
    }

    private static bool IsBypass(JsonObject rootObj)
        => rootObj["permissions"] is JsonObject perms &&
           perms["defaultMode"] is JsonValue mode &&
           mode.TryGetValue<string>(out var m) &&
           string.Equals(m, BypassMode, StringComparison.Ordinal);

    /// <summary>
    /// True when the file as it was before LlamaLauncher first changed it already had
    /// bypassPermissions. That is the pristine .llamalauncher.bak copy; when there is none and
    /// LlamaLauncher has never written the file (no .llamalauncher.prev either), the file on
    /// disk is still the original. When neither tells (a file LlamaLauncher created), false.
    /// </summary>
    private static bool WasInOriginalFile(string path)
    {
        var pristine = path + AgentConfigFile.PristineSuffix;
        string? source = File.Exists(pristine) ? pristine
            : File.Exists(path) && !File.Exists(path + AgentConfigFile.PreviousSuffix) ? path
            : null;
        if (source is null) return false;

        return AgentConfigFile.TryLoad(source, SchemaUrl, Label, out var original, out _, out _, out _)
               && IsBypass(original);
    }

    // ---- File I/O ----------------------------------------------------------

    /// <summary>Stash first (so no setting is replaced without a copy), then the file, then drop a used stash.</summary>
    private static bool Save(string path, JsonObject rootObj, YoloPlan plan, out string backupNote, out string error)
    {
        backupNote = string.Empty;
        if (plan.StashToWrite is not null && AgentConfigFile.WriteStash(path, plan.StashToWrite) is { } stashError)
        {
            error = $"Could not save a copy of your permission settings ({stashError}); {Label} were not changed.";
            return false;
        }

        if (!AgentConfigFile.TrySave(path, rootObj, Label, out backupNote, out error))
            return false;

        if (plan.DeleteStashAfterSave)
            AgentConfigFile.DeleteStash(path);
        return true;
    }
}
