using System.Text.Json.Nodes;
using LlamaLauncher.Models;

namespace LlamaLauncher.Services;

/// <summary>
/// The GitHub MCP server entry, as OpenCode and Kilo store it (the two share one layout), and the
/// rule that its credential is always an <c>{env:GITHUB_PERSONAL_ACCESS_TOKEN}</c> reference, never
/// the token itself. Claude Code is handled separately through its own CLI (<see cref="ClaudeCli"/>).
/// </summary>
internal static class GitHubMcp
{
    public const string Id = "github";
    public const string EnvVar = "GITHUB_PERSONAL_ACCESS_TOKEN";

    /// <summary>What goes in the config in place of the token.</summary>
    public static string Reference => "{env:" + EnvVar + "}";

    /// <summary>The Authorization header value (OpenCode/Kilo placeholder syntax).</summary>
    public static string BearerReference => "Bearer " + Reference;

    /// <summary>The same header in Claude Code's placeholder syntax.</summary>
    public static string ClaudeBearerReference => "Bearer ${" + EnvVar + "}";

    /// <summary>
    /// Header that makes GitHub's remote MCP server offer only its read tools (no pushing, no
    /// creating or merging pull requests, no editing issues). Absent means read and write.
    /// </summary>
    public const string ReadOnlyHeader = "X-MCP-Readonly";

    /// <summary>The older local server (<c>@modelcontextprotocol/server-github</c>) reads this instead.</summary>
    public const string ReadOnlyEnvVar = "GITHUB_READ_ONLY";

    public static McpServerDefinition Definition => McpCatalog.All.First(d => d.Id == Id);

    /// <summary>
    /// Makes sure the file has an enabled GitHub server that reads its token from the environment.
    /// A missing entry is added from the catalog; an existing one (found by key or by URL) is kept and
    /// only its credential and read-only setting are changed. Nothing else in the entry is touched.
    /// </summary>
    /// <param name="readOnly">True: the server offers read tools only. False: read and write.
    /// Null: the entry's read-only setting is left as it is.</param>
    /// <returns>A short description of what changed, safe to show (never contains a token).</returns>
    public static string Apply(JsonObject root, bool? readOnly, out bool replacedLiteralSecret)
    {
        replacedLiteralSecret = false;
        var def = Definition;
        var before = Container(root);
        var wasThere = before is not null && OpenCodeSyncService.FindExisting(before, def) is not null;
        OpenCodeSyncService.ApplyMcp(root, [def], new HashSet<string>([Id], StringComparer.OrdinalIgnoreCase));

        var container = Container(root);
        var key = container is null ? null : OpenCodeSyncService.FindExisting(container, def);
        if (container?[key ?? ""] is not JsonObject entry)
            return "GitHub server could not be added";

        var changed = new List<string>();
        if (!wasThere) changed.Add("added (reads its token from " + EnvVar + ")");
        if (entry["url"] is not null)
        {
            var headers = entry["headers"] as JsonObject ?? new JsonObject();
            if (SetCredential(headers, "Authorization", BearerReference, ref replacedLiteralSecret))
                changed.Add("Authorization header now reads the token from " + EnvVar);
            if (readOnly is { } ro && SetReadOnly(headers, ReadOnlyHeader, ro))
                changed.Add(ReadOnlyNote(ro));
            entry["headers"] = headers;
            if (entry["oauth"] is null) entry["oauth"] = false;
        }
        else
        {
            // A local server (the older @modelcontextprotocol/server-github) takes it as an env var.
            var env = entry["environment"] as JsonObject ?? new JsonObject();
            if (SetCredential(env, EnvVar, Reference, ref replacedLiteralSecret))
                changed.Add("environment now reads the token from " + EnvVar);
            if (readOnly is { } ro && SetReadOnly(env, ReadOnlyEnvVar, ro))
                changed.Add(ReadOnlyNote(ro));
            entry["environment"] = env;
        }

        if (replacedLiteralSecret)
            changed.Add("a hard-coded token in this entry was replaced (it is still in any backup copy: delete those)");

        return changed.Count == 0
            ? "GitHub server already set up" + (readOnly is { } mode ? " (" + (mode ? "read-only" : "read and write") + ")" : "")
            : "GitHub server set up: " + string.Join("; ", changed);
    }

    /// <summary>What the read-only switch now does, for result messages.</summary>
    public static string ReadOnlyNote(bool readOnly)
        => readOnly ? "read-only (agents can read GitHub but not change it)" : "read and write";

    /// <summary>Adds or removes the read-only flag; true when something changed.</summary>
    private static bool SetReadOnly(JsonObject bag, string key, bool readOnly)
    {
        var current = bag[key] is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;
        if (readOnly)
        {
            if (string.Equals(current, "true", StringComparison.OrdinalIgnoreCase)) return false;
            bag[key] = "true";
            return true;
        }
        if (!bag.ContainsKey(key)) return false;
        bag.Remove(key);
        return true;
    }

    /// <summary>
    /// Removes the GitHub entry, but only when it is exactly what <see cref="Apply"/> writes. An entry
    /// the user customised is left alone.
    /// </summary>
    public static string Remove(JsonObject root)
    {
        var def = Definition;
        var container = Container(root);
        var key = container is null ? null : OpenCodeSyncService.FindExisting(container, def);
        if (container?[key ?? ""] is not JsonObject entry)
            return "no GitHub server in the file";

        var ours = entry["url"] is JsonValue u && u.TryGetValue<string>(out var url)
                   && string.Equals(url, def.Url, StringComparison.OrdinalIgnoreCase)
                   && entry["headers"]?["Authorization"]?.GetValue<string>() == BearerReference;
        if (!ours)
            return "the GitHub server entry was changed by you, so it was left in place";

        container.Remove(key!);
        return "GitHub server removed";
    }

    private static JsonObject? Container(JsonObject root)
    {
        if (root["mcp"] is not JsonObject mcp) return null;
        return mcp["servers"] as JsonObject ?? mcp;
    }

    private static bool LooksLikeToken(string text)
        => System.Text.RegularExpressions.Regex.IsMatch(text, @"(gh[pousr]_|github_pat_)[A-Za-z0-9_]{10,}");

    /// <summary>Sets <paramref name="key"/> to the reference; true when the value actually changed.</summary>
    private static bool SetCredential(JsonObject bag, string key, string reference, ref bool replacedLiteral)
    {
        var current = bag[key] is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;
        if (string.Equals(current, reference, StringComparison.Ordinal)) return false;

        // Anything that is not an {env:...} placeholder is treated as a pasted secret, and so is a
        // placeholder whose "variable name" is really a token (a common mistake: {env:ghp_...}).
        if (current is { Length: > 0 }
            && (!current.Contains("{env:", StringComparison.Ordinal) || LooksLikeToken(current)))
            replacedLiteral = true;
        bag[key] = reference;
        return true;
    }
}
