using System.Text.RegularExpressions;

namespace LlamaLauncher.Services;

/// <summary>
/// Masks values that look like credentials before text reaches the UI, the log, or an
/// error message. Conservative on purpose: it only touches obvious key/token patterns.
/// </summary>
public static partial class SecretMask
{
    public const string Placeholder = "<hidden>";

    // "apiKey": "value", token=value, Authorization: Bearer value, ...
    [GeneratedRegex("""(?i)("?(?:api[_-]?key|token|secret|password|authorization|client[_-]?secret)"?\s*[:=]\s*"?)(?:Bearer\s+)?[^"\s,}]+""")]
    private static partial Regex KeyValue();

    // Well-known token shapes.
    [GeneratedRegex(@"\b(?:ghp|gho|ghu|ghs|ghr|github_pat)_[A-Za-z0-9_]{16,}\b|\bsk-[A-Za-z0-9_\-]{16,}\b")]
    private static partial Regex Known();

    public static string Mask(string text)
    {
        if (string.IsNullOrEmpty(text)) return text;
        var masked = Known().Replace(text, Placeholder);
        // Leave {env:NAME} placeholders alone: they are references, not secrets.
        masked = KeyValue().Replace(masked, m =>
            m.Value.Contains("{env:", StringComparison.Ordinal) ? m.Value : m.Groups[1].Value + Placeholder);
        return masked;
    }
}
