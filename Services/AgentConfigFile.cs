using System;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace LlamaLauncher.Services;

/// <summary>
/// Shared, crash-safe I/O for the agent config files LlamaLauncher edits (opencode.json and
/// Claude Code's settings.json). These are the user's own files, so every write:
/// <list type="bullet">
/// <item>goes through <see cref="AtomicFile"/> (temp file + rename), so a crash, power loss or
/// full disk leaves the old file or the new one, never a truncated mix;</item>
/// <item>keeps the file exactly as it was before LlamaLauncher first touched it as
/// <c>&lt;file&gt;.llamalauncher.bak</c> (taken once, never overwritten);</item>
/// <item>keeps the version just before this write as <c>&lt;file&gt;.llamalauncher.prev</c>.</item>
/// </list>
/// It also keeps the "stash" that lets YOLO-DANGEROUS put back the permission settings it
/// replaced (see <see cref="WriteStash"/>).
/// </summary>
internal static class AgentConfigFile
{
    public const string PristineSuffix = ".llamalauncher.bak";
    public const string PreviousSuffix = ".llamalauncher.prev";
    public const string StashSuffix = ".llamalauncher-yolo.json";

    private static readonly JsonDocumentOptions ReadOptions = new()
    {
        AllowTrailingCommas = true,
        CommentHandling = JsonCommentHandling.Skip
    };

    private static readonly JsonSerializerOptions WriteOptions = new() { WriteIndented = true };

    /// <summary>
    /// Reads <paramref name="path"/> as a JSON object. A missing or blank file gives a new object
    /// with <paramref name="schemaUrl"/>. <paramref name="hasComments"/> is true when the file has
    /// // or /* */ comments, which a rewrite cannot keep.
    /// </summary>
    public static bool TryLoad(string path, string schemaUrl, string label,
                               out JsonObject rootObj, out bool existed, out bool hasComments, out string error)
    {
        error = string.Empty;
        hasComments = false;
        existed = File.Exists(path);

        if (!existed)
        {
            rootObj = new JsonObject { ["$schema"] = schemaUrl };
            return true;
        }

        try
        {
            var text = File.ReadAllText(path);
            if (string.IsNullOrWhiteSpace(text))
            {
                rootObj = new JsonObject { ["$schema"] = schemaUrl };
                return true;
            }

            var parsed = JsonNode.Parse(text, documentOptions: ReadOptions);
            if (parsed is not JsonObject obj)
            {
                // An array or scalar root is not a config we understand. Refuse rather than
                // replace the user's file with a fresh object.
                rootObj = new JsonObject();
                error = $"{label} is not a JSON object; not touching it.";
                return false;
            }

            rootObj = obj;
            hasComments = ContainsComments(text);
            return true;
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException or ArgumentException)
        {
            rootObj = new JsonObject();
            error = $"Failed to read {label}: {ex.Message}";
            return false;
        }
    }

    /// <summary>
    /// Writes <paramref name="rootObj"/> atomically, keeping the pristine and previous-version
    /// backups. <paramref name="note"/> mentions a backup taken for the first time, or is empty.
    /// </summary>
    public static bool TrySave(string path, JsonObject rootObj, string label, out string note, out string error)
    {
        error = string.Empty;
        note = string.Empty;
        try
        {
            if (File.Exists(path))
            {
                var pristine = path + PristineSuffix;
                if (!File.Exists(pristine))
                {
                    try
                    {
                        AtomicFile.Copy(path, pristine, overwrite: false);
                        note = $"; your original file was backed up to {pristine}";
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                    {
                        note = $"; could not back up the original file ({ex.Message})";
                    }
                }
            }

            AtomicFile.WriteAllText(path, rootObj.ToJsonString(WriteOptions) + Environment.NewLine,
                                    path + PreviousSuffix, out var previousError);
            if (previousError is not null)
                note += $"; the previous version could not be kept as {path + PreviousSuffix} ({previousError})";
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException
                                       or NotSupportedException or JsonException or InvalidOperationException)
        {
            error = $"Failed to write {label}: {ex.Message}";
            return false;
        }
    }

    /// <summary>Text appended to a result message when the file's comments were dropped.</summary>
    public static string CommentsNote(string path, bool hadComments)
        => hadComments
            ? $"; NOTE: comments in the file could not be kept (the previous version is at {path + PreviousSuffix})"
            : string.Empty;

    /// <summary>True when the JSON text contains // or /* */ comments (outside strings).</summary>
    public static bool ContainsComments(string text)
    {
        try
        {
            var reader = new Utf8JsonReader(Encoding.UTF8.GetBytes(text), new JsonReaderOptions
            {
                AllowTrailingCommas = true,
                CommentHandling = JsonCommentHandling.Allow
            });
            while (reader.Read())
            {
                if (reader.TokenType == JsonTokenType.Comment) return true;
            }
            return false;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    // ---- YOLO stash ----------------------------------------------------------------

    /// <summary>
    /// The settings YOLO-DANGEROUS replaced, kept beside the config file so turning YOLO off
    /// can put them back. A sidecar file rather than a key in the config, because OpenCode's
    /// schema rejects unknown keys.
    /// </summary>
    public static string StashPath(string configPath) => configPath + StashSuffix;

    public static bool TryReadStash(string configPath, out JsonObject? stash)
    {
        stash = null;
        var path = StashPath(configPath);
        try
        {
            if (!File.Exists(path)) return false;
            stash = JsonNode.Parse(File.ReadAllText(path), documentOptions: ReadOptions) as JsonObject;
            return stash is not null;
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    /// <summary>Writes the stash; returns an error message, or null on success.</summary>
    public static string? WriteStash(string configPath, JsonObject stash)
    {
        try
        {
            AtomicFile.WriteAllText(StashPath(configPath), stash.ToJsonString(WriteOptions) + Environment.NewLine);
            return null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return ex.Message;
        }
    }

    public static void DeleteStash(string configPath)
    {
        try
        {
            var path = StashPath(configPath);
            if (File.Exists(path)) File.Delete(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // A leftover stash is harmless: the next YOLO-on replaces it.
        }
    }
}
