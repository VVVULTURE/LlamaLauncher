using System.Text.RegularExpressions;

namespace LlamaLauncher.Services;

/// <summary>
/// Masks values that look like credentials before text reaches the UI, the log, or an
/// error message. Conservative on purpose: it only touches obvious key/token patterns.
/// </summary>
public static partial class SecretMask
{
    public const string Placeholder = "<hidden>";

    // "apiKey": "value", token=value, Authorization: Bearer value, ... A quoted value is masked up
    // to its closing quote (so "pa,ss}word" is hidden whole); an unquoted one up to a space, comma or }.
    [GeneratedRegex("""(?i)("?(?:api[_-]?key|token|secret|password|authorization|client[_-]?secret)"?\s*[:=]\s*)(?:"(?:Bearer\s+)?(?<q>[^"]*)"|(?:Bearer\s+)?(?<u>[^"\s,}]+))""")]
    private static partial Regex KeyValue();

    // Well-known token shapes.
    [GeneratedRegex(@"\b(?:ghp|gho|ghu|ghs|ghr|github_pat)_[A-Za-z0-9_]{16,}\b|\bsk-[A-Za-z0-9_\-]{16,}\b|\bhf_[A-Za-z0-9]{16,}\b")]
    private static partial Regex Known();

    // llama-server flags whose next argument (or =value) is a secret: --api-key KEY, --hf-token TOKEN, -hft TOKEN.
    // --api-key-file and --ssl-key-file take paths and are left alone.
    [GeneratedRegex("""(?<!\S)(?<flag>--api-key|--hf-token|-hft)(?<sep>\s+|=)(?:"(?:[^"\\]|\\.)*"|\S+)""")]
    private static partial Regex SecretFlag();

    // user:password@ in a URL (https://user:pass@host/...).
    [GeneratedRegex(@"(?i)\b(?<scheme>[a-z][a-z0-9+.\-]*://)[^\s/@:""]+:[^\s/@""]+@")]
    private static partial Regex UrlCredentials();

    public static string Mask(string text)
    {
        if (string.IsNullOrEmpty(text)) return text;
        var masked = Known().Replace(text, Placeholder);
        masked = UrlCredentials().Replace(masked, m => m.Groups["scheme"].Value + Placeholder + "@");
        // Leave {env:NAME} and ${NAME} placeholders alone: they are references, not secrets.
        masked = KeyValue().Replace(masked, m =>
        {
            var value = m.Groups["q"].Success ? m.Groups["q"].Value : m.Groups["u"].Value;
            if (value.Contains("{env:", StringComparison.Ordinal) || value.StartsWith("${", StringComparison.Ordinal))
                return m.Value;
            return m.Groups[1].Value + (m.Groups["q"].Success ? "\"" + Placeholder + "\"" : Placeholder);
        });
        return masked;
    }

    /// <summary>
    /// <see cref="Mask"/> plus the values of llama-server's secret flags (<c>--api-key</c>,
    /// <c>--hf-token</c>, <c>-hft</c>), for a command line that is shown or logged.
    /// </summary>
    public static string MaskCommandLine(string commandLine)
    {
        if (string.IsNullOrEmpty(commandLine)) return commandLine;
        var masked = SecretFlag().Replace(commandLine, m => m.Groups["flag"].Value + m.Groups["sep"].Value + Placeholder);
        return Mask(masked);
    }
}
