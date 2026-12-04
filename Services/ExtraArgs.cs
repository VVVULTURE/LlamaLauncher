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
/// <c>--mmproj "{models}/mmproj-Qwen3.8-27B-BF16.gguf"</c>. An unquoted use is quoted
/// automatically when the folder contains spaces, so the path stays one argument.</item>
/// <item>If <c>--mmproj</c> names a file that isn't there, it is dropped together with
/// <c>--no-mmproj-offload</c> (which means nothing without a projector), so the model still
/// starts, just without image input. A relative path is checked against llama-server's folder
/// (its working directory) when that is known.</item>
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
        => Expand(extra, modelsFolder, serverDirectory: null, out note);

    /// <summary>
    /// Expands <paramref name="extra"/>; <paramref name="note"/> explains anything dropped.
    /// <paramref name="serverDirectory"/> is llama-server's working directory, used to check a
    /// relative <c>--mmproj</c> path; null leaves relative paths unchecked.
    /// </summary>
    public static string Expand(string? extra, string? modelsFolder, string? serverDirectory, out string? note)
    {
        note = null;
        if (string.IsNullOrWhiteSpace(extra)) return string.Empty;

        var folder = (modelsFolder ?? string.Empty).TrimEnd('\\', '/');
        var trimmed = extra.Trim();
        var usesToken = trimmed.Contains(ModelsToken, StringComparison.OrdinalIgnoreCase);
        var result = ReplaceModelsToken(trimmed, folder);

        var match = MmprojArg().Match(result);
        if (match.Success)
        {
            var path = match.Groups["path"].Value;
            // Relative paths resolve against llama-server's working directory (its own folder).
            var resolved = Path.IsPathRooted(path) ? path
                : string.IsNullOrWhiteSpace(serverDirectory) || path.Length == 0 ? null
                : Path.Combine(serverDirectory, path);
            if (resolved is not null && !File.Exists(resolved))
            {
                result = result.Remove(match.Index, match.Length);
                result = NoMmprojOffload().Replace(result, string.Empty);
                result = ExtraSpaces().Replace(result, " ").Trim();
                note = usesToken && folder.Length == 0
                    ? "The models folder is not set, so {models} in the extra arguments can't be resolved; " +
                      "starting without image input."
                    : $"Vision file not found ({path}); starting without image input. " +
                      "Download the mmproj file into the models folder to enable it.";
            }
        }

        return result;
    }

    /// <summary>
    /// Replaces {models} with <paramref name="folder"/>. Where the token sits in an argument
    /// that isn't quoted and the folder has a space or tab, the value is quoted
    /// (<c>--mmproj {models}/a.gguf</c> becomes <c>--mmproj "C:\My Models/a.gguf"</c>, and
    /// <c>--mmproj={models}/a.gguf</c> becomes <c>--mmproj="C:\My Models/a.gguf"</c>), so the
    /// path stays one argument.
    /// </summary>
    private static string ReplaceModelsToken(string text, string folder)
    {
        if (text.IndexOf(ModelsToken, StringComparison.OrdinalIgnoreCase) < 0) return text;
        if (folder.IndexOfAny(new[] { ' ', '\t' }) < 0)
            return text.Replace(ModelsToken, folder, StringComparison.OrdinalIgnoreCase);

        var sb = new StringBuilder(text.Length + folder.Length + 8);
        var i = 0;
        while (i < text.Length)
        {
            if (char.IsWhiteSpace(text[i])) { sb.Append(text[i++]); continue; }

            // One argument: up to the next whitespace outside quotes.
            var start = i;
            var inQuotes = false;
            while (i < text.Length && (inQuotes || !char.IsWhiteSpace(text[i])))
            {
                if (text[i] == '"') inQuotes = !inQuotes;
                i++;
            }
            var arg = text[start..i];

            if (arg.IndexOf(ModelsToken, StringComparison.OrdinalIgnoreCase) < 0 || arg.Contains('"'))
            {
                sb.Append(arg.Replace(ModelsToken, folder, StringComparison.OrdinalIgnoreCase));
                continue;
            }

            var expanded = arg.Replace(ModelsToken, folder, StringComparison.OrdinalIgnoreCase);
            var eq = expanded.StartsWith('-') ? expanded.IndexOf('=') : -1;
            if (eq > 0)
                sb.Append(expanded, 0, eq + 1).Append('"').Append(expanded, eq + 1, expanded.Length - eq - 1).Append('"');
            else
                sb.Append('"').Append(expanded).Append('"');
        }
        return sb.ToString();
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
    /// Splits an extra-args string into arguments exactly as llama-server will receive them
    /// from <see cref="System.Diagnostics.ProcessStartInfo.Arguments"/> (the Win32
    /// CommandLineToArgvW rules .NET applies on every platform): whitespace separates
    /// arguments, double quotes group (and are removed), <c>\"</c> is a literal quote,
    /// backslashes are literal unless they precede a quote, and <c>""</c> inside quotes is a
    /// literal quote. So <c>"{\"reasoning_effort\":\"high\"}"</c> is the JSON
    /// <c>{"reasoning_effort":"high"}</c>, as llama-server sees it.
    /// </summary>
    public static List<string> Tokenize(string? s)
    {
        var list = new List<string>();
        if (string.IsNullOrEmpty(s)) return list;

        var sb = new StringBuilder();
        var inQuotes = false;
        var hasToken = false; // "" is an (empty) argument of its own
        var i = 0;

        while (i < s.Length)
        {
            var ch = s[i];
            if (ch == '\\')
            {
                var start = i;
                while (i < s.Length && s[i] == '\\') i++;
                var count = i - start;
                if (i < s.Length && s[i] == '"')
                {
                    sb.Append('\\', count / 2);
                    if (count % 2 == 1)
                    {
                        sb.Append('"'); // escaped quote
                        i++;
                    }
                    // even: the quote is handled as a delimiter on the next pass
                }
                else
                {
                    sb.Append('\\', count);
                }
                hasToken = true;
                continue;
            }

            if (ch == '"')
            {
                if (inQuotes && i + 1 < s.Length && s[i + 1] == '"')
                {
                    sb.Append('"'); // "" inside quotes
                    i += 2;
                }
                else
                {
                    inQuotes = !inQuotes;
                    i++;
                }
                hasToken = true;
                continue;
            }

            if (char.IsWhiteSpace(ch) && !inQuotes)
            {
                if (hasToken) { list.Add(sb.ToString()); sb.Clear(); hasToken = false; }
                i++;
                continue;
            }

            sb.Append(ch);
            hasToken = true;
            i++;
        }

        if (hasToken) list.Add(sb.ToString());
        return list;
    }
}
