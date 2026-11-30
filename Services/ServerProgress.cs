using System;
using System.Collections.Generic;
using System.Globalization;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace LlamaLauncher.Services;

/// <summary>Progress of one llama-server slot, from GET /slots.</summary>
/// <param name="Id">Slot id.</param>
/// <param name="TaskId">Task (request) the slot is on, or -1.</param>
/// <param name="IsProcessing">True while the slot is reading a prompt or generating.</param>
/// <param name="ContextSize">The slot's context size (n_ctx).</param>
/// <param name="TokensInContext">Tokens in the slot's KV cache, prompt plus generated (n_prompt_tokens).</param>
/// <param name="PromptTokensProcessed">Prompt tokens read so far in this request (cache hits excluded).</param>
/// <param name="TokensGenerated">Tokens generated so far in this request (n_decoded).</param>
public sealed record SlotState(
    int Id,
    int TaskId,
    bool IsProcessing,
    int ContextSize,
    int TokensInContext,
    int PromptTokensProcessed,
    int TokensGenerated);

/// <summary>What a /slots poll returned.</summary>
public enum SlotsStatus
{
    Ok,
    /// <summary>The server answered 503: it is still loading the model.</summary>
    Loading,
    /// <summary>The endpoint is off (--no-slots) or missing in this build.</summary>
    Unsupported,
    /// <summary>No answer: the server isn't listening yet, or has stopped.</summary>
    Unreachable
}

/// <summary>Polls llama-server's /slots endpoint, which reports per-request token counts while a request runs.</summary>
public sealed class SlotsPoller : IDisposable
{
    private readonly HttpClient _http = new() { Timeout = TimeSpan.FromSeconds(3) };

    public async Task<(SlotsStatus Status, IReadOnlyList<SlotState> Slots)> PollAsync(
        string host, int port, CancellationToken cancel)
    {
        // 0.0.0.0 / :: mean "all interfaces" when listening; connect to loopback instead.
        var target = host is "0.0.0.0" or "::" or "[::]" or "" ? "127.0.0.1" : host;
        if (target.Contains(':') && !target.StartsWith('[')) target = "[" + target + "]";
        var url = string.Create(CultureInfo.InvariantCulture, $"http://{target}:{port}/slots");

        try
        {
            using var response = await _http.GetAsync(url, cancel).ConfigureAwait(false);
            if (response.StatusCode == HttpStatusCode.ServiceUnavailable)
                return (SlotsStatus.Loading, Array.Empty<SlotState>());
            if (response.StatusCode is HttpStatusCode.NotImplemented or HttpStatusCode.NotFound)
                return (SlotsStatus.Unsupported, Array.Empty<SlotState>());
            if (!response.IsSuccessStatusCode)
                return (SlotsStatus.Unreachable, Array.Empty<SlotState>());

            var json = await response.Content.ReadAsStringAsync(cancel).ConfigureAwait(false);
            return (SlotsStatus.Ok, Parse(json));
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException
                                       or InvalidOperationException or UriFormatException)
        {
            return (SlotsStatus.Unreachable, Array.Empty<SlotState>());
        }
    }

    /// <summary>Parses the JSON array that /slots returns. Unknown or missing fields read as 0.</summary>
    public static IReadOnlyList<SlotState> Parse(string json)
    {
        var list = new List<SlotState>();
        using var doc = JsonDocument.Parse(json);
        if (doc.RootElement.ValueKind != JsonValueKind.Array) return list;

        foreach (var slot in doc.RootElement.EnumerateArray())
        {
            if (slot.ValueKind != JsonValueKind.Object) continue;

            var decoded = 0;
            if (slot.TryGetProperty("next_token", out var next))
            {
                var first = next.ValueKind == JsonValueKind.Array && next.GetArrayLength() > 0 ? next[0] : next;
                if (first.ValueKind == JsonValueKind.Object) decoded = Int(first, "n_decoded");
            }

            list.Add(new SlotState(
                Int(slot, "id"),
                slot.TryGetProperty("id_task", out _) ? Int(slot, "id_task") : -1,
                slot.TryGetProperty("is_processing", out var p) && p.ValueKind == JsonValueKind.True,
                Int(slot, "n_ctx"),
                Int(slot, "n_prompt_tokens"),
                Int(slot, "n_prompt_tokens_processed"),
                decoded));
        }
        return list;
    }

    private static int Int(JsonElement obj, string name)
    {
        if (!obj.TryGetProperty(name, out var v)) return 0;
        return v.ValueKind == JsonValueKind.Number && v.TryGetInt64(out var n)
            ? (int)Math.Clamp(n, int.MinValue, int.MaxValue)
            : 0;
    }

    public void Dispose() => _http.Dispose();
}

/// <summary>A timing line llama-server prints when a request finishes (or while a long prompt is read).</summary>
public abstract record ServerTiming;

/// <summary>"prompt eval time = ... ms / N tokens (..., R tokens per second)".</summary>
public sealed record PromptTiming(double Milliseconds, int Tokens, double TokensPerSecond) : ServerTiming;

/// <summary>"eval time = ... ms / N tokens (..., R tokens per second)".</summary>
public sealed record GenerationTiming(double Milliseconds, int Tokens, double TokensPerSecond) : ServerTiming;

/// <summary>"draft acceptance = 0.38213 (233 accepted / 609 generated)" (also the older "draft acceptance rate").</summary>
public sealed record DraftTiming(double Rate) : ServerTiming;

/// <summary>Reads the end-of-request timing lines out of llama-server's output.</summary>
public static class ServerTimingParser
{
    private static readonly Regex Prompt = new(
        @"prompt eval time =\s*([\d.]+) ms /\s*(\d+) tokens \(.*?([\d.]+|inf|nan) tokens per second\)",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly Regex Generation = new(
        @"(?<!prompt )\beval time =\s*([\d.]+) ms /\s*(\d+) tokens \(.*?([\d.]+|inf|nan) tokens per second\)",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly Regex Draft = new(
        @"draft acceptance(?: rate)? =\s*([\d.]+)",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    public static ServerTiming? Parse(string line)
    {
        if (line.Length < 12 || line.IndexOf(" = ", StringComparison.Ordinal) < 0) return null;

        var m = Prompt.Match(line);
        if (m.Success)
            return new PromptTiming(D(m.Groups[1].Value), I(m.Groups[2].Value), D(m.Groups[3].Value));

        m = Generation.Match(line);
        if (m.Success)
            return new GenerationTiming(D(m.Groups[1].Value), I(m.Groups[2].Value), D(m.Groups[3].Value));

        m = Draft.Match(line);
        if (m.Success)
            return new DraftTiming(D(m.Groups[1].Value));

        return null;
    }

    private static double D(string s)
        => double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out var v) && double.IsFinite(v) ? v : 0;

    private static int I(string s)
        => int.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out var v) ? v : 0;
}
