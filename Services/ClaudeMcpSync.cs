using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using LlamaLauncher.Models;

namespace LlamaLauncher.Services;

/// <summary>
/// Puts the servers ticked under Agent tools into Claude Code, as user-scope MCP servers, through
/// Claude Code's own CLI (<c>claude mcp add-json</c> / <c>claude mcp remove</c>). Claude Code's
/// <c>.claude.json</c> is only read, to see what is there already; it is never written directly.
/// <list type="bullet">
/// <item>A ticked server that is missing is added. One that is already there, under its own name or
/// (found by its signature, as for OpenCode) under another, is left exactly as it is.</item>
/// <item>An unticked server is removed only when its entry is still exactly what this class adds.
/// Claude Code has no "disabled" flag for user-scope servers, so this is the only way to turn one
/// off; an entry you changed is never removed.</item>
/// <item>The GitHub server is not handled here: it carries a credential and is managed by
/// Setup > Add GitHub authentication (<see cref="GitHubAuthService"/>).</item>
/// </list>
/// Environment references are written in Claude Code's syntax (<c>${NAME}</c>), never resolved.
/// </summary>
public sealed class ClaudeMcpSync
{
    public readonly record struct Result(bool Ok, bool Changed, string Message);

    private readonly ClaudeCli _cli;

    public ClaudeMcpSync(ClaudeCli cli) => _cli = cli;

    public Result Apply(IReadOnlyList<McpServerDefinition> catalog, IReadOnlySet<string> enabledIds)
    {
        if (!_cli.IsInstalled)
            return new Result(false, false, "Claude Code was not found (a native claude.exe is needed); nothing changed.");

        var stored = _cli.ReadUserServers();
        if (stored is null)
            return new Result(false, false, "Claude Code's settings file could not be read; nothing changed.");

        // FindExisting understands the OpenCode/Kilo layout, so Claude Code's entries are shown to it
        // in that shape: { "command": [command, ...args] } or { "url": ... }.
        var view = new JsonObject();
        foreach (var (name, node) in stored)
            if (node is JsonObject entry) view[name] = ToSearchShape(entry);

        var added = new List<string>();
        var removed = new List<string>();
        var kept = new List<string>();
        var errors = new List<string>();

        foreach (var def in catalog)
        {
            if (string.Equals(def.Id, GitHubMcp.Id, StringComparison.OrdinalIgnoreCase)) continue;

            var want = enabledIds.Contains(def.Id);
            var key = OpenCodeSyncService.FindExisting(view, def);

            if (want)
            {
                if (key is not null)
                {
                    kept.Add(key);
                    continue;
                }
                var outcome = _cli.AddJsonMcp(def.Id, BuildEntry(def));
                if (outcome.Ok) added.Add(def.Id);
                else errors.Add($"{def.Id}: {outcome.Message}");
                continue;
            }

            if (key is null || stored[key] is not JsonObject current) continue;
            if (!IsOurs(current, def))
            {
                kept.Add(key + " (yours, left in place although unticked)");
                continue;
            }
            var removal = _cli.RemoveMcp(key);
            if (removal.Ok) removed.Add(key);
            else errors.Add($"{key}: {removal.Message}");
        }

        var parts = new List<string>
        {
            $"MCP (user scope): {added.Count} added, {removed.Count} removed, {kept.Count} already there"
        };
        if (added.Count > 0) parts.Add("added " + string.Join(", ", added));
        if (removed.Count > 0) parts.Add("removed " + string.Join(", ", removed));
        var leftInPlace = kept.Where(k => k.EndsWith(')')).ToList();
        if (leftInPlace.Count > 0) parts.Add("kept " + string.Join(", ", leftInPlace));
        if (errors.Count > 0) parts.Add("FAILED: " + string.Join("; ", errors));
        if (enabledIds.Contains(GitHubMcp.Id))
            parts.Add("GitHub is set up in Setup > Add GitHub authentication");

        var anyLocal = catalog.Any(d => enabledIds.Contains(d.Id) && d.Transport == McpTransport.Local && d.Command.Count > 0);
        if (anyLocal && CommandLocator.PathQuoteWarning() is { Length: > 0 } pathWarning)
            parts.Add(pathWarning);

        var changed = added.Count > 0 || removed.Count > 0;
        if (changed) parts.Add("start a new Claude Code session to load them");
        return new Result(errors.Count == 0, changed, string.Join("; ", parts));
    }

    /// <summary>The entry this class adds for <paramref name="def"/>, in Claude Code's layout.</summary>
    internal static JsonObject BuildEntry(McpServerDefinition def)
    {
        if (def.Transport == McpTransport.Remote)
        {
            var entry = new JsonObject { ["type"] = "http", ["url"] = def.Url };
            if (def.Headers.Count > 0)
                entry["headers"] = new JsonObject(def.Headers.Select(h =>
                    new KeyValuePair<string, JsonNode?>(h.Key, ToClaudeReferences(h.Value))));
            return entry;
        }

        var local = new JsonObject
        {
            ["type"] = "stdio",
            ["command"] = def.Command[0],
            ["args"] = new JsonArray(def.Command.Skip(1).Select(a => (JsonNode?)JsonValue.Create(a)).ToArray())
        };
        if (def.Environment.Count > 0)
            local["env"] = new JsonObject(def.Environment.Select(e =>
                new KeyValuePair<string, JsonNode?>(e.Key, ToClaudeReferences(e.Value))));
        return local;
    }

    /// <summary>True when <paramref name="stored"/> is exactly what <see cref="BuildEntry"/> writes.</summary>
    internal static bool IsOurs(JsonObject stored, McpServerDefinition def)
        => JsonNode.DeepEquals(stored, BuildEntry(def));

    /// <summary><c>{env:NAME}</c> (OpenCode and Kilo) becomes <c>${NAME}</c> (Claude Code).</summary>
    internal static string ToClaudeReferences(string value)
        => Regex.Replace(value, @"\{env:([A-Za-z_][A-Za-z0-9_]*)\}", m => "${" + m.Groups[1].Value + "}");

    private static JsonObject ToSearchShape(JsonObject entry)
    {
        var shape = new JsonObject();
        if (entry["url"] is JsonValue url) shape["url"] = url.DeepClone();
        if (entry["command"] is JsonValue command)
        {
            var parts = new JsonArray(command.DeepClone());
            if (entry["args"] is JsonArray args)
                foreach (var a in args) parts.Add(a?.DeepClone());
            shape["command"] = parts;
        }
        return shape;
    }
}
