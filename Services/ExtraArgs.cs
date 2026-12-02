using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;

namespace LlamaLauncher.Services;

/// <summary>
/// Prepares a profile's Extra Arguments for llama-server:
/// <list type="bullet">
/// <item><c>{models}</c> is replaced with the models folder, so shared profiles can point at
/// files such as a vision projector without a machine-specific path:
/// <c>--mmproj "{models}/mmproj-Qwen3.8-27B-BF16.gguf"</c>.</item>
/// <item>If <c>--mmproj</c> names a file that isn't there, it is dropped (with
/// <c>--no-mmproj-offload</c>), so the model still starts, just without image input.</item>
/// </list>
/// </summary>
public static partial class ExtraArgs
{
    public const string ModelsToken = "{models}";

    // "--mmproj path", "-mm path", "--mmproj=path" or "-mm=path" (path optionally quoted).
    // The same flag forms VisionArg() accepts, so a missing projector given as --mmproj=...
    // is dropped here instead of reaching llama-server (which would refuse to start).
    [GeneratedRegex("""(?<!\S)(?:--mmproj|-mm)(?:\s+|=)(?:"(?<path>[^"]*)"|(?<path>\S+))""")]
    private static partial Regex MmprojArg();

    [GeneratedRegex(@"\s*--no-mmproj-offload\b")]
    private static partial Regex NoMmprojOffload();

    [GeneratedRegex(@"\s{2,}")]
    private static partial Regex ExtraSpaces();

    /// <summary>Expands <paramref name="extra"/>; <paramref name="note"/> explains anything dropped.</summary>
    public static string Expand(string? extra, string? modelsFolder, out string? note)
    {
        note = null;
        if (string.IsNullOrWhiteSpace(extra)) return string.Empty;

        var folder = (modelsFolder ?? string.Empty).TrimEnd('\\', '/');
        var result = extra.Trim().Replace(ModelsToken, folder, StringComparison.OrdinalIgnoreCase);

        var match = MmprojArg().Match(result);
        if (match.Success)
        {
            var path = match.Groups["path"].Value;
            // Relative paths resolve against llama-server's own folder, so only check absolute ones.
            if (Path.IsPathRooted(path) && !File.Exists(path))
            {
                result = result.Remove(match.Index, match.Length);
                result = NoMmprojOffload().Replace(result, string.Empty);
                result = ExtraSpaces().Replace(result, " ").Trim();
                note = $"Vision file not found ({path}); starting without image input. " +
                       "Download the mmproj file into the models folder to enable it.";
            }
        }

        return result;
    }

    /// <summary>Expands without reporting what was dropped.</summary>
    public static string Expand(string? extra, string? modelsFolder) => Expand(extra, modelsFolder, out _);

    // A vision projector given by path or URL (--mmproj, -mm, --mmproj-url, -mmu), in either
    // "--flag value" or "--flag=value" form. --mmproj-offload/--no-mmproj-offload don't count.
    [GeneratedRegex("""(?<!\S)(?:--mmproj|-mm|--mmproj-url|-mmu)(?:\s+|=)\S""")]
    private static partial Regex VisionArg();

    [GeneratedRegex("""(?<!\S)--no-mmproj(?!\S)""")]
    private static partial Regex NoMmproj();

    /// <summary>
    /// True when the profile will start llama-server with a vision projector, so the model
    /// accepts images. Uses the expanded arguments: an absolute <c>--mmproj</c> path whose
    /// file is missing is dropped by <see cref="Expand(string?, string?, out string?)"/>, so it
    /// doesn't count. <c>--no-mmproj</c> turns image input off.
    /// </summary>
    public static bool HasVision(string? extra, string? modelsFolder)
    {
        var expanded = Expand(extra, modelsFolder);
        return expanded.Length > 0 && VisionArg().IsMatch(expanded) && !NoMmproj().IsMatch(expanded);
    }

    /// <summary>
    /// Splits an extra-args string into arguments: whitespace separates them, and double
    /// quotes group (and are removed from) a value that contains spaces.
    /// </summary>
    public static List<string> Tokenize(string? s)
    {
        var list = new List<string>();
        if (string.IsNullOrEmpty(s)) return list;

        var sb = new StringBuilder();
        var inQuotes = false;

        foreach (var ch in s)
        {
            if (ch == '"')
            {
                inQuotes = !inQuotes;
            }
            else if (char.IsWhiteSpace(ch) && !inQuotes)
            {
                if (sb.Length > 0) { list.Add(sb.ToString()); sb.Clear(); }
            }
            else
            {
                sb.Append(ch);
            }
        }

        if (sb.Length > 0) list.Add(sb.ToString());
        return list;
    }
}
