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
/// Claude Code goes back to Anthropic's servers.
/// </para>
/// </summary>
public sealed class ClaudeCodeSyncService
{
    public readonly record struct Result(bool Changed, string Message);

    private const string SchemaUrl = "https://json.schemastore.org/claude-code-settings.json";
    private const string BackupSuffix = ".llamalauncher.bak";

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

        if (!TryLoad(settingsPath, out var rootObj, out var existed, out var error))
            return new Result(false, error);

        var backupNote = existed ? BackupOnce(settingsPath) : string.Empty;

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

        var yoloNote = ApplyYolo(rootObj, yoloDangerous);

        if (!TrySave(settingsPath, rootObj, out error))
            return new Result(false, error);

        var verb = existed ? "Updated" : "Created";
        var note = $"{verb} Claude Code settings: model \"{alias}\" at http://{clientHost}:{port}, " +
                   $"context {context}, max output {output}; {yoloNote}";
        if (alias.StartsWith("claude-", StringComparison.OrdinalIgnoreCase))
            note += ". WARNING: Claude Code ignores the context override for aliases starting " +
                    "with \"claude-\"; rename the profile alias";
        return new Result(true, note + backupNote + ".");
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

        if (!TryLoad(settingsPath, out var rootObj, out _, out var error))
            return new Result(false, error);

        var removed = 0;
        if (rootObj["env"] is JsonObject env)
        {
            foreach (var key in ManagedEnvKeys)
                if (env.Remove(key)) removed++;
            if (env.Count == 0)
                rootObj.Remove("env");
        }

        var yoloNote = ApplyYolo(rootObj, enable: false);

        if (!TrySave(settingsPath, rootObj, out error))
            return new Result(false, error);

        var backup = settingsPath + BackupSuffix;
        var backupNote = File.Exists(backup) ? $"; your original file is still at {backup}" : string.Empty;
        return new Result(true,
            $"Restored Claude Code to Anthropic: removed {removed} local-model setting(s); {yoloNote}{backupNote}.");
    }

    // ---- YOLO-DANGEROUS ----------------------------------------------------

    /// <summary>
    /// On: permissions.defaultMode = bypassPermissions (every tool runs without asking) and
    /// skips the startup confirmation. Off: removes both, but only when the mode is still
    /// bypassPermissions, so a mode you chose yourself (acceptEdits, plan...) is kept.
    /// </summary>
    private static string ApplyYolo(JsonObject rootObj, bool enable)
    {
        if (enable)
        {
            if (rootObj["permissions"] is not JsonObject permissions)
            {
                permissions = new JsonObject();
                rootObj["permissions"] = permissions;
            }
            permissions["defaultMode"] = BypassMode;
            rootObj["skipDangerousModePermissionPrompt"] = true;
            return "YOLO-DANGEROUS on (bypassPermissions)";
        }

        if (rootObj["permissions"] is JsonObject perms &&
            perms["defaultMode"] is JsonValue mode &&
            mode.TryGetValue<string>(out var m) &&
            string.Equals(m, BypassMode, StringComparison.Ordinal))
        {
            perms.Remove("defaultMode");
            if (perms.Count == 0)
                rootObj.Remove("permissions");
            rootObj.Remove("skipDangerousModePermissionPrompt");
            return "YOLO-DANGEROUS off (bypassPermissions removed)";
        }

        return "YOLO-DANGEROUS off";
    }

    // ---- File I/O ----------------------------------------------------------

    /// <summary>
    /// The first time LlamaLauncher changes an existing settings file, copies it to
    /// settings.json.llamalauncher.bak so the original can always be recovered.
    /// </summary>
    private static string BackupOnce(string path)
    {
        var backup = path + BackupSuffix;
        if (File.Exists(backup)) return string.Empty;

        try
        {
            File.Copy(path, backup, overwrite: false);
            return $"; backed up your previous settings to {backup}";
        }
        catch (Exception ex)
        {
            return $"; could not back up the previous settings ({ex.Message})";
        }
    }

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
                rootObj = new JsonObject();
                error = "Claude Code settings file is not a JSON object; not touching it.";
                return false;
            }
            rootObj = parsed as JsonObject ?? new JsonObject { ["$schema"] = SchemaUrl };
            return true;
        }
        catch (Exception ex)
        {
            rootObj = new JsonObject();
            error = $"Failed to parse Claude Code settings: {ex.Message}";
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
            // Temp file + rename, so a crash mid-write can never leave a truncated settings file.
            AtomicFile.WriteAllText(path, rootObj.ToJsonString(writeOptions) + Environment.NewLine);
            return true;
        }
        catch (Exception ex)
        {
            error = $"Failed to write Claude Code settings: {ex.Message}";
            return false;
        }
    }
}
