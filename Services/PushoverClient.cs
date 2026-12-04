using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace LlamaLauncher.Services;

/// <summary>One push notification.</summary>
/// <param name="Title">Shown in bold; Pushover allows 250 characters.</param>
/// <param name="Message">The body; Pushover allows 1024 characters.</param>
/// <param name="Priority">-2 to 1 (2, emergency, needs retry/expire and isn't used here).</param>
public sealed record PushMessage(string Title, string Message, int Priority = 0);

/// <summary>What Pushover said.</summary>
/// <param name="Ok">Pushover accepted the request (status 1).</param>
/// <param name="Message">Why not, or what was confirmed, in plain words.</param>
/// <param name="Devices">For a key check: the account's active device names.</param>
public sealed record PushResult(bool Ok, string Message, IReadOnlyList<string>? Devices = null);

/// <summary>
/// Minimal client for the Pushover message API (pushover.net/api): POST
/// https://api.pushover.net/1/messages.json with the app token, user key and message, and
/// POST .../1/users/validate.json to check the keys. The keys are never logged.
/// </summary>
public sealed partial class PushoverClient : IDisposable
{
    public const string MessagesUrl = "https://api.pushover.net/1/messages.json";
    public const string ValidateUrl = "https://api.pushover.net/1/users/validate.json";

    public const int MaxMessage = 1024;
    public const int MaxTitle = 250;

    private readonly HttpClient _http;

    public PushoverClient(HttpMessageHandler? handler = null)
    {
        _http = handler is null ? new HttpClient() : new HttpClient(handler);
        _http.Timeout = TimeSpan.FromSeconds(15);
    }

    // Application tokens and user/group keys: 30 characters, [A-Za-z0-9], case-sensitive.
    [GeneratedRegex("^[A-Za-z0-9]{30}$")]
    private static partial Regex KeyShape();

    // Device names: up to 25 characters of [A-Za-z0-9_-]; several may be comma-separated.
    [GeneratedRegex("^[A-Za-z0-9_-]{1,25}(,[A-Za-z0-9_-]{1,25})*$")]
    private static partial Regex DeviceShape();

    /// <summary>Null when the key looks like a Pushover key or token, otherwise what is wrong.</summary>
    public static string? CheckKeyShape(string? value, string label)
    {
        var v = value?.Trim() ?? string.Empty;
        if (v.Length == 0) return $"{label} is empty.";
        if (!KeyShape().IsMatch(v))
            return $"{label} should be 30 letters and digits (it is {v.Length} characters" +
                   (v.Any(c => !char.IsAsciiLetterOrDigit(c)) ? ", with other characters" : string.Empty) + ").";
        return null;
    }

    /// <summary>Null when the device field is empty or a valid device name list.</summary>
    public static string? CheckDeviceShape(string? device)
    {
        var d = device?.Trim() ?? string.Empty;
        if (d.Length == 0 || DeviceShape().IsMatch(d)) return null;
        return "Device names are up to 25 letters, digits, - or _ (separate several with commas).";
    }

    public async Task<PushResult> SendAsync(string appToken, string userKey, string device, PushMessage message,
                                            CancellationToken cancel = default)
    {
        var fields = new List<KeyValuePair<string, string>>
        {
            new("token", appToken.Trim()),
            new("user", userKey.Trim()),
            new("title", Clip(message.Title, MaxTitle)),
            new("message", Clip(string.IsNullOrWhiteSpace(message.Message) ? message.Title : message.Message, MaxMessage)),
            new("priority", Math.Clamp(message.Priority, -2, 1).ToString(System.Globalization.CultureInfo.InvariantCulture))
        };
        if (!string.IsNullOrWhiteSpace(device))
            fields.Add(new("device", device.Trim()));

        return await PostAsync(MessagesUrl, fields, isValidate: false, cancel).ConfigureAwait(false);
    }

    /// <summary>Checks the user key with the app token (and the device, if given) without sending anything.</summary>
    public async Task<PushResult> ValidateAsync(string appToken, string userKey, string device,
                                                CancellationToken cancel = default)
    {
        var fields = new List<KeyValuePair<string, string>>
        {
            new("token", appToken.Trim()),
            new("user", userKey.Trim())
        };
        if (!string.IsNullOrWhiteSpace(device))
            fields.Add(new("device", device.Trim()));

        return await PostAsync(ValidateUrl, fields, isValidate: true, cancel).ConfigureAwait(false);
    }

    private async Task<PushResult> PostAsync(string url, List<KeyValuePair<string, string>> fields, bool isValidate,
                                             CancellationToken cancel)
    {
        HttpResponseMessage response;
        string body;
        try
        {
            using var content = new FormUrlEncodedContent(fields);
            response = await _http.PostAsync(url, content, cancel).ConfigureAwait(false);
            body = await response.Content.ReadAsStringAsync(cancel).ConfigureAwait(false);
        }
        catch (TaskCanceledException) when (!cancel.IsCancellationRequested)
        {
            return new PushResult(false, "Pushover did not answer within 15 seconds.");
        }
        catch (HttpRequestException ex)
        {
            return new PushResult(false, "Could not reach Pushover: " + ex.Message);
        }

        using (response)
        {
            if (response.StatusCode == HttpStatusCode.TooManyRequests)
                return new PushResult(false, "Pushover's monthly message limit for this app is used up (HTTP 429).");

            var (status, errors, devices) = ParseBody(body);
            if (status == 1 && response.IsSuccessStatusCode)
            {
                if (!isValidate)
                    return new PushResult(true, "Sent." + RemainingNote(response));
                IReadOnlyList<string> list = devices ?? new List<string>();
                return new PushResult(true,
                    list.Count == 0 ? "Keys are valid." : "Keys are valid. Devices: " + string.Join(", ", list) + ".",
                    list);
            }

            if (errors.Count > 0)
                return new PushResult(false, "Pushover refused it: " + string.Join("; ", errors));
            return new PushResult(false, $"Pushover answered HTTP {(int)response.StatusCode} ({response.ReasonPhrase}).");
        }
    }

    private static string RemainingNote(HttpResponseMessage response)
    {
        if (response.Headers.TryGetValues("X-Limit-App-Remaining", out var values) &&
            int.TryParse(values.FirstOrDefault(), out var remaining))
            return $" {remaining:N0} messages left this month for this Pushover app.";
        return string.Empty;
    }

    internal static (int Status, List<string> Errors, List<string>? Devices) ParseBody(string body)
    {
        var errors = new List<string>();
        List<string>? devices = null;
        var status = 0;
        try
        {
            using var doc = JsonDocument.Parse(body);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return (0, errors, null);
            if (root.TryGetProperty("status", out var s) && s.ValueKind == JsonValueKind.Number)
                status = s.GetInt32();
            if (root.TryGetProperty("errors", out var e) && e.ValueKind == JsonValueKind.Array)
                errors.AddRange(e.EnumerateArray().Where(x => x.ValueKind == JsonValueKind.String).Select(x => x.GetString()!));
            if (root.TryGetProperty("devices", out var d) && d.ValueKind == JsonValueKind.Array)
                devices = d.EnumerateArray().Where(x => x.ValueKind == JsonValueKind.String).Select(x => x.GetString()!).ToList();
        }
        catch (JsonException)
        {
            // Not JSON (a proxy error page): the HTTP status is reported instead.
        }
        return (status, errors, devices);
    }

    /// <summary>Shortens to <paramref name="max"/> characters, ending with "…" when cut.</summary>
    public static string Clip(string? text, int max)
    {
        var t = (text ?? string.Empty).Trim();
        if (t.Length <= max) return t;
        // Don't split a surrogate pair.
        var cut = max - 1;
        if (char.IsHighSurrogate(t[cut - 1])) cut--;
        return t[..cut] + "…";
    }

    public void Dispose() => _http.Dispose();
}
