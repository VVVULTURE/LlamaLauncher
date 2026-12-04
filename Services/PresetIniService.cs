using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using LlamaLauncher.Models;

namespace LlamaLauncher.Services;

/// <summary>
/// Serialises the managed model profiles into the native llama.cpp INI preset
/// format (the <c>--models-preset</c> router file, see
/// https://github.com/ggml-org/llama.cpp/blob/master/docs/preset.md).
///
/// Each configured profile becomes a <c>[section]</c> whose name is the model id
/// used to address it in router mode. Keys are llama-server long options with the
/// leading dashes removed; booleans are written as <c>1</c>/<c>0</c> and Flash
/// Attention as <c>on</c>. The exact set of emitted keys mirrors
/// <see cref="LlamaServerLauncher.BuildArguments"/> so that launching a profile
/// through this app and launching llama-server directly against the INI produce
/// the same configuration.
///
/// Host/port are intentionally omitted from the per-model sections: in router
/// mode the server binds a single socket, so those belong on the llama-server
/// command line (they are surfaced in the file header comment instead).
///
/// Value encoding follows llama.cpp's own preset reader (common/preset.cpp): a value is
/// everything after <c>key =</c> up to the end of the line, taken verbatim. There is no
/// quoting or escaping, so values are written unquoted (JSON such as
/// <c>{"reasoning_effort": "high"}</c> and an <c>=</c> inside a value are fine), line breaks
/// are folded to spaces, and a value containing <c>;</c> or <c>#</c> - which the reader
/// treats as the start of a comment, silently cutting the value short - is left out with
/// a warning. Keys must match <c>[A-Za-z_][A-Za-z0-9_.-]*</c>; one that doesn't would make
/// llama-server reject the whole file, so it is skipped too.
/// </summary>
public sealed class PresetIniService
{
    private static readonly CultureInfo Ci = CultureInfo.InvariantCulture;
    private static readonly char[] CommentChars = { ';', '#' };

    /// <summary>Problems found by the last <see cref="Build"/>: values or keys that couldn't be written.</summary>
    public IReadOnlyList<string> Warnings { get; private set; } = Array.Empty<string>();

    /// <summary>
    /// Writes the preset to <paramref name="path"/> and returns the number of profiles written.
    /// <paramref name="caps"/> must already be known (see <see cref="ServerCapabilities.TryGetCached"/>):
    /// detecting it here would run <c>llama-server --help</c> on the caller's (UI) thread.
    /// <paramref name="changed"/> is false when the file already had exactly this content and
    /// was left alone.
    /// </summary>
    public int Write(AppConfig config, string path, ServerCapabilities caps, string? capsWarning, out bool changed)
    {
        var configured = config.Models.Values.Where(m => m.IsConfigured).ToList();
        var text = Build(config, path, caps, capsWarning);

        changed = true;
        try
        {
            if (File.Exists(path) && string.Equals(File.ReadAllText(path), text, StringComparison.Ordinal))
                changed = false;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Can't compare; just write it.
        }

        if (changed)
            AtomicFile.WriteAllText(path, text);
        return configured.Count;
    }

    /// <summary>Builds the full INI text. <paramref name="selfPath"/> is only used in the header comment.</summary>
    /// <param name="caps">What the llama-server build accepts; null treats it as a pre-<c>--load-mode</c> build.</param>
    /// <param name="capsWarning">Why <paramref name="caps"/> could not be detected, if so.</param>
    public string Build(AppConfig config, string? selfPath = null, ServerCapabilities? caps = null, string? capsWarning = null)
    {
        caps ??= ServerCapabilities.Legacy;
        var configured = config.Models.Values.Where(m => m.IsConfigured).ToList();
        var warnings = new List<string>();
        Warnings = warnings;

        var host = string.IsNullOrWhiteSpace(configured.FirstOrDefault()?.Host)
            ? "127.0.0.1"
            : configured[0].Host;
        var port = (configured.FirstOrDefault()?.Port ?? 8080).ToString(Ci);
        var self = OneLine(string.IsNullOrWhiteSpace(selfPath) ? "config.ini" : selfPath);
        host = OneLine(host);

        // The app runs llama-server with CUDA_DEVICE_ORDER=PCI_BUS_ID whenever a profile picks
        // GPUs, so "device = CUDA1" means nvidia-smi's GPU 1. The router must be started the same way.
        var usesGpuSettings = configured.Any(m => LlamaServerLauncher.BuildEnvironment(m).Count > 0);
        var envPrefix = !usesGpuSettings ? string.Empty
            : OperatingSystem.IsWindows() ? "set CUDA_DEVICE_ORDER=PCI_BUS_ID && " : "CUDA_DEVICE_ORDER=PCI_BUS_ID ";

        if (capsWarning is not null && configured.Any(m => m.NoMmap || m.Mlock))
            warnings.Add(capsWarning + " The mmap/mlock keys in the preset may not match your llama-server build.");

        var sb = new StringBuilder();
        sb.AppendLine("; llama-server model presets - generated by LlamaLauncher.");
        sb.AppendLine("; This is a llama.cpp INI preset (router mode). Editing it here is fine, but");
        sb.AppendLine("; the app overwrites it whenever profiles change.");
        sb.AppendLine("; Docs: https://github.com/ggml-org/llama.cpp/blob/master/docs/preset.md");
        sb.AppendLine(";");
        sb.AppendLine("; Launch the router directly from llama-server:");
        sb.AppendLine($";   {envPrefix}llama-server --models-preset \"{self}\" --host {host} --port {port}");
        // The router serves every model on one address; profiles may each name their own.
        var addresses = configured
            .Select(m => (string.IsNullOrWhiteSpace(m.Host) ? "127.0.0.1" : OneLine(m.Host.Trim())) + ":" + m.Port.ToString(Ci))
            .Distinct(System.StringComparer.OrdinalIgnoreCase).ToList();
        if (addresses.Count > 1)
        {
            sb.AppendLine($"; (host and port are the first profile's. The profiles use {addresses.Count} different addresses:");
            sb.AppendLine($";  {string.Join(", ", addresses.Take(6))}{(addresses.Count > 6 ? ", ..." : string.Empty)}.");
            sb.AppendLine("; The router serves all of them on the one address you start it with.)");
        }
        if (usesGpuSettings)
        {
            sb.AppendLine(";");
            sb.AppendLine("; Some profiles pick GPUs. \"device = CUDA<n>\" uses nvidia-smi's GPU numbers only when");
            sb.AppendLine("; CUDA_DEVICE_ORDER=PCI_BUS_ID is set for the router, as in the command above.");
        }
        sb.AppendLine(";");
        sb.AppendLine("; Then address a model by its [section] name (the JSON \"model\" field), or set");
        sb.AppendLine("; load-on-startup = true under a section to have it load automatically.");
        sb.AppendLine();

        if (configured.Count == 0)
        {
            sb.AppendLine("; (no configured profiles yet)");
            return sb.ToString();
        }

        var used = new HashSet<string>(System.StringComparer.Ordinal);

        foreach (var m in configured)
        {
            var section = UniqueSection(SanitizeSection(m.ProfileName), used);
            void Kv(StringBuilder b, string key, string value) => WriteKv(b, warnings, section, key, value);

            sb.Append('[').Append(section).Append(']').AppendLine();
            Kv(sb, "model", Path.Combine(config.ModelsFolder, m.FileName));
            if (!string.IsNullOrWhiteSpace(m.Alias)) Kv(sb, "alias", m.Alias);

            Kv(sb, "n-gpu-layers", m.GpuLayers.ToString(Ci));
            if (m.NCpuMoe > 0) Kv(sb, "n-cpu-moe", m.NCpuMoe.ToString(Ci));
            if (m.FlashAttention) Kv(sb, "flash-attn", "on");
            Kv(sb, "ctx-size", m.ContextSize.ToString(Ci));

            // Multi-GPU: the same -sm/-ts/-mg the launcher passes, and --device in place of the
            // CUDA_VISIBLE_DEVICES the launcher sets (a preset can't set environment variables).
            var gpu = LlamaServerLauncher.GpuSplitFor(m);
            if (gpu.Devices.Count > 0)
                Kv(sb, "device", string.Join(",", gpu.Devices.Select(d => "CUDA" + d.ToString(Ci))));
            if (gpu.Mode is not null) Kv(sb, "split-mode", gpu.Mode);
            if (gpu.TensorSplit is not null) Kv(sb, "tensor-split", gpu.TensorSplit);
            if (gpu.MainGpuPosition is int mainGpu) Kv(sb, "main-gpu", mainGpu.ToString(Ci));

            if (m.SpeculativeEnabled && !string.IsNullOrWhiteSpace(m.SpecType))
            {
                Kv(sb, "spec-type", m.SpecType);
                Kv(sb, "spec-draft-n-max", m.SpecDraftNMax.ToString(Ci));
            }

            if (!string.IsNullOrWhiteSpace(m.CacheTypeK)) Kv(sb, "cache-type-k", m.CacheTypeK);
            if (!string.IsNullOrWhiteSpace(m.CacheTypeV)) Kv(sb, "cache-type-v", m.CacheTypeV);
            if (m.KvUnified) Kv(sb, "kv-unified", "1");

            // Integer perf flags: 0 means "omit - use llama-server's own default".
            if (m.Parallel > 0) Kv(sb, "parallel", m.Parallel.ToString(Ci));
            if (m.BatchSize > 0) Kv(sb, "batch-size", m.BatchSize.ToString(Ci));
            if (m.UBatchSize > 0) Kv(sb, "ubatch-size", m.UBatchSize.ToString(Ci));
            if (m.Threads > 0) Kv(sb, "threads", m.Threads.ToString(Ci));
            if (m.ThreadsBatch > 0) Kv(sb, "threads-batch", m.ThreadsBatch.ToString(Ci));
            if (m.ThreadsHttp > 0) Kv(sb, "threads-http", m.ThreadsHttp.ToString(Ci));

            if (caps.HasLoadMode)
            {
                var mode = caps.LoadModeFor(m.NoMmap, m.Mlock);
                if (mode is not null) Kv(sb, "load-mode", mode);
                if (caps.LoadModeNote(m.NoMmap, m.Mlock) is { } loadNote)
                {
                    warnings.Add($"[{section}] {loadNote}");
                    sb.Append("; ").AppendLine(loadNote);
                }
            }
            else
            {
                // --no-mmap on the CLI == mmap disabled == mmap = 0 in the preset.
                if (m.NoMmap) Kv(sb, "mmap", "0");
                if (m.Mlock) Kv(sb, "mlock", "1");
            }
            if (m.Jinja) Kv(sb, "jinja", "1");
            if (!string.IsNullOrWhiteSpace(m.ChatTemplateFile))
                Kv(sb, "chat-template-file", m.ChatTemplateFile.Trim());
            if (m.CacheReuse > 0) Kv(sb, "cache-reuse", m.CacheReuse.ToString(Ci));
            if (!string.IsNullOrWhiteSpace(m.ChatTemplateKwargs))
                Kv(sb, "chat-template-kwargs", m.ChatTemplateKwargs.Trim());
            if (m.Perf) Kv(sb, "perf", "1");

            if (m.SamplingEnabled)
            {
                Kv(sb, "temp", m.Temperature.ToString(Ci));
                Kv(sb, "top-p", m.TopP.ToString(Ci));
                Kv(sb, "top-k", m.TopK.ToString(Ci));
                Kv(sb, "min-p", m.MinP.ToString(Ci));
                Kv(sb, "presence-penalty", m.PresencePenalty.ToString(Ci));
            }

            // Same expansion the launcher uses, including its check of a relative --mmproj path
            // against llama-server's folder, so the preset and a launch from the app agree.
            var extra = ExtraArgs.Expand(m.ExtraArgs, config.ModelsFolder, ServerDirectory(config), out var extraNote);
            if (extraNote is not null)
            {
                // Same drop the launcher reports at start-up (e.g. a missing vision projector).
                warnings.Add($"[{section}] {extraNote}");
                sb.Append("; ").AppendLine(OneLine(extraNote));
            }
            if (extra.Length > 0)
            {
                // Keep the expanded args as a comment for transparency, then translate the
                // long-form (--key value / --flag) ones into preset keys.
                // The comment is masked (--api-key, --hf-token, URL passwords): it is only there to
                // read. The key = value lines below must carry the real values for llama-server.
                sb.Append("; extra args: ").AppendLine(OneLine(SecretMask.MaskCommandLine(extra)));
                foreach (var (key, value) in ParseExtraArgs(extra))
                    Kv(sb, key, value);
            }

            sb.AppendLine();
        }

        return sb.ToString();
    }

    /// <summary>
    /// Writes one <c>key = value</c> line, or a comment explaining why it couldn't be
    /// represented (see the class remarks for the reader's rules).
    /// </summary>
    private static void WriteKv(StringBuilder sb, List<string> warnings, string section, string key, string value)
    {
        if (!IsValidKey(key))
        {
            warnings.Add($"[{section}] skipped option \"{OneLine(key)}\": not a valid preset key.");
            sb.Append("; skipped option (not a valid preset key): ").AppendLine(OneLine(key));
            return;
        }

        value = OneLine(value).Trim();
        if (value.IndexOfAny(CommentChars) >= 0)
        {
            warnings.Add($"[{section}] {key} left out of the preset: its value contains ';' or '#', which " +
                         "llama-server's preset reader treats as a comment. Launching from the app is unaffected.");
            sb.Append("; ").Append(key).AppendLine(" left out: its value contains ';' or '#' (comment characters in a preset)");
            return;
        }

        sb.Append(key).Append(" = ").Append(value).AppendLine();
    }

    /// <summary>llama.cpp's preset key grammar: <c>[a-zA-Z_] [a-zA-Z0-9_.-]*</c>.</summary>
    private static bool IsValidKey(string key)
    {
        if (key.Length == 0 || !(IsAsciiLetter(key[0]) || key[0] == '_')) return false;
        foreach (var c in key)
        {
            if (!(IsAsciiLetter(c) || char.IsAsciiDigit(c) || c is '_' or '.' or '-')) return false;
        }
        return true;

        static bool IsAsciiLetter(char c) => c is >= 'a' and <= 'z' or >= 'A' and <= 'Z';
    }

    /// <summary>Folds line breaks to spaces: the preset format has no multi-line values.</summary>
    private static string OneLine(string value)
        => value.Replace("\r\n", " ").Replace('\r', ' ').Replace('\n', ' ');

    /// <summary>Section headers are read verbatim between [ and ]; strip brackets and line breaks.</summary>
    private static string SanitizeSection(string name)
    {
        if (string.IsNullOrWhiteSpace(name)) return "model";
        var s = OneLine(name).Replace('[', '(').Replace(']', ')').Trim();
        return s.Length == 0 ? "model" : s;
    }

    private static string UniqueSection(string basis, HashSet<string> used)
    {
        var candidate = basis;
        var i = 2;
        while (!used.Add(candidate))
            candidate = $"{basis} ({i++})";
        return candidate;
    }

    /// <summary>llama-server's folder (its working directory when the app launches it), or null when unknown.</summary>
    private static string? ServerDirectory(AppConfig config)
        => string.IsNullOrWhiteSpace(config.LlamaServerPath) ? null : Path.GetDirectoryName(config.LlamaServerPath.Trim());

    /// <summary>
    /// Options whose value is free text that may itself start with '-' (a key, a token, a name).
    /// llama-server always takes the next argument as such an option's value, so the preset must too.
    /// </summary>
    private static readonly HashSet<string> FreeTextOptions = new(StringComparer.Ordinal)
    {
        "api-key", "hf-token", "hft", "alias", "a"
    };

    /// <summary>
    /// Translates a CLI-style extra-args string into preset key/value pairs. Options are
    /// <c>--name</c>, <c>--name=value</c> or a short form such as <c>-fa</c> / <c>-mm</c>
    /// (llama-server's preset reader accepts every registered option name, short ones
    /// included, without the dashes). A following token becomes the value unless it is itself
    /// an option (a negative number such as <c>--seed -1</c> is a value); otherwise the option
    /// is treated as a boolean (<c>= 1</c>). Tokens are split exactly as llama-server receives
    /// them from the launcher (Win32 command-line rules), so the INI and the app agree.
    /// </summary>
    private static IEnumerable<(string Key, string Value)> ParseExtraArgs(string extra)
    {
        var tokens = ExtraArgs.Tokenize(extra);
        for (var i = 0; i < tokens.Count; i++)
        {
            var tok = tokens[i];
            if (!tok.StartsWith('-') || IsNumber(tok)) continue;

            var key = tok.StartsWith("--", StringComparison.Ordinal) ? tok[2..] : tok[1..];
            if (key.Length == 0) continue;

            var eq = key.IndexOf('=');
            if (eq > 0)
            {
                yield return (key[..eq], key[(eq + 1)..]);
                continue;
            }

            if (i + 1 < tokens.Count && (IsValueToken(tokens[i + 1]) || FreeTextOptions.Contains(key)))
            {
                yield return (key, tokens[i + 1]);
                i++;
            }
            else
            {
                yield return (key, "1");
            }
        }
    }

    private static bool IsNumber(string token)
        => double.TryParse(token, NumberStyles.Float, CultureInfo.InvariantCulture, out _);

    /// <summary>A token that is a value rather than another option: anything not starting with '-', or a negative number.</summary>
    private static bool IsValueToken(string token)
        => !token.StartsWith('-') || IsNumber(token);
}
