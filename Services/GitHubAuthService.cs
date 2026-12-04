using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;

namespace LlamaLauncher.Services;

/// <summary>Reads and writes the per-user environment (a seam so tests never touch the real one).</summary>
public interface IUserEnvironment
{
    /// <summary>True when a value set here survives a restart and reaches newly started programs.</summary>
    bool CanPersist { get; }

    string? Get(string name);

    /// <summary>Sets (or, with null, deletes) a value. Returns an error message, or null on success.</summary>
    string? Set(string name, string? value);
}

/// <summary>Windows: the per-user environment (HKCU\Environment). Elsewhere only this process is changed.</summary>
public sealed class SystemUserEnvironment : IUserEnvironment
{
    public bool CanPersist => OperatingSystem.IsWindows();

    public string? Get(string name)
        => (CanPersist ? Environment.GetEnvironmentVariable(name, EnvironmentVariableTarget.User) : null)
           ?? Environment.GetEnvironmentVariable(name);

    public string? Set(string name, string? value)
    {
        try
        {
            if (CanPersist)
                Environment.SetEnvironmentVariable(name, value, EnvironmentVariableTarget.User);
            Environment.SetEnvironmentVariable(name, value); // also this process, so tools it starts see it
            return null;
        }
        catch (Exception ex) when (ex is System.Security.SecurityException or UnauthorizedAccessException
                                       or IOException or ArgumentException)
        {
            return SecretMask.Mask(ex.Message);
        }
    }
}

/// <summary>
/// Adds GitHub authentication to Kilo, OpenCode and/or Claude Code in one step. The token is stored
/// once, in the per-user environment variable <c>GITHUB_PERSONAL_ACCESS_TOKEN</c>; each tool's config
/// only holds a reference to that variable. The token is never written to a config file, a log, or a
/// message from this class.
/// </summary>
public sealed class GitHubAuthService
{
    public const string EnvVar = GitHubMcp.EnvVar;

    public enum Tool { Kilo, OpenCode, ClaudeCode }

    /// <summary>The outcome of asking GitHub about a token.</summary>
    public sealed record TokenCheck(bool Reachable, bool Valid, string Message, string Login,
                                    string Kind, IReadOnlyList<string> Scopes);

    /// <summary>One line per step, safe to show.</summary>
    public sealed record Report(bool Ok, IReadOnlyList<string> Lines)
    {
        /// <summary>The tools whose add or remove step worked.</summary>
        public IReadOnlySet<Tool> Succeeded { get; init; } = new HashSet<Tool>();
    }

    private readonly IUserEnvironment _env;
    private readonly KiloSyncService _kilo;
    private readonly OpenCodeSyncService _opencode;
    private readonly ClaudeCli _claude;
    private readonly HttpClient _http;
    private readonly string _apiBase;

    public GitHubAuthService(IUserEnvironment? env = null, KiloSyncService? kilo = null,
                             OpenCodeSyncService? opencode = null, ClaudeCli? claude = null,
                             HttpClient? http = null, string apiBase = "https://api.github.com")
    {
        _env = env ?? new SystemUserEnvironment();
        _kilo = kilo ?? new KiloSyncService(new KiloCli());
        _opencode = opencode ?? new OpenCodeSyncService();
        _claude = claude ?? new ClaudeCli();
        _http = http ?? new HttpClient { Timeout = TimeSpan.FromSeconds(15) };
        _apiBase = apiBase.TrimEnd('/');
    }

    public bool CanPersistToken => _env.CanPersist;

    /// <summary>True when the environment variable already holds a token.</summary>
    public bool HasStoredToken => !string.IsNullOrEmpty(_env.Get(EnvVar));

    public bool ClaudeInstalled => _claude.IsInstalled;

    // ---- Token -------------------------------------------------------------------------

    public static string Classify(string token)
    {
        if (token.StartsWith("github_pat_", StringComparison.Ordinal)) return "fine-grained personal access token";
        if (token.StartsWith("ghp_", StringComparison.Ordinal)) return "classic personal access token";
        if (token.StartsWith("gho_", StringComparison.Ordinal) || token.StartsWith("ghu_", StringComparison.Ordinal)
            || token.StartsWith("ghs_", StringComparison.Ordinal) || token.StartsWith("ghr_", StringComparison.Ordinal))
            return "GitHub app/OAuth token (not a personal access token)";
        return "token of unrecognised format";
    }

    /// <summary>Returns a problem description, or null when the text could be a token.</summary>
    public static string? FormatProblem(string? token)
    {
        if (string.IsNullOrWhiteSpace(token)) return "Paste your GitHub token first.";
        var t = token.Trim();
        if (t.Any(char.IsWhiteSpace)) return "That does not look like a token: it contains spaces or line breaks.";
        if (t.Length is < 20 or > 255) return "That does not look like a GitHub token (wrong length).";
        if (t.StartsWith("{env:", StringComparison.Ordinal) || t.StartsWith("${", StringComparison.Ordinal))
            return "Paste the token itself, not a variable reference.";
        return null;
    }

    /// <summary>Asks GitHub who the token belongs to. Never throws; a network failure is reported as "unreachable".</summary>
    public async Task<TokenCheck> CheckAsync(string token, CancellationToken ct = default)
    {
        token = token.Trim();
        var kind = Classify(token);
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, _apiBase + "/user");
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            request.Headers.UserAgent.ParseAdd("LlamaLauncher");
            request.Headers.Accept.ParseAdd("application/vnd.github+json");
            request.Headers.Add("X-GitHub-Api-Version", "2022-11-28");

            using var response = await _http.SendAsync(request, ct).ConfigureAwait(false);
            if (response.StatusCode == HttpStatusCode.Unauthorized)
                return new TokenCheck(true, false, "GitHub rejected this token (expired, revoked or mistyped).", "", kind, []);
            if (!response.IsSuccessStatusCode)
                return new TokenCheck(false, false, $"GitHub answered {(int)response.StatusCode}; the token could not be checked.", "", kind, []);

            var scopes = response.Headers.TryGetValues("X-OAuth-Scopes", out var values)
                ? values.SelectMany(v => v.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)).ToList()
                : new List<string>();

            var login = "";
            try
            {
                using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false));
                if (doc.RootElement.TryGetProperty("login", out var l)) login = l.GetString() ?? "";
            }
            catch (JsonException) { /* the login is only for display */ }

            var message = $"Token accepted by GitHub{(login.Length > 0 ? $" (account {login})" : "")}: {kind}";
            if (kind.StartsWith("classic", StringComparison.Ordinal))
                message += scopes.Count > 0 ? $", scopes: {string.Join(", ", scopes)}" : ", no scopes";
            if (kind.StartsWith("classic", StringComparison.Ordinal) && !scopes.Contains("repo"))
                message += ". Warning: without the \"repo\" scope it cannot reach private repositories";
            return new TokenCheck(true, true, message + ".", login, kind, scopes);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or OperationCanceledException)
        {
            return new TokenCheck(false, false, "Could not reach GitHub to check the token.", "", kind, []);
        }
    }

    // ---- Add / remove ------------------------------------------------------------------

    /// <summary>
    /// Checks the token with GitHub, stores it in the environment variable, and points each chosen tool at it.
    /// Nothing is changed when the token is malformed or GitHub rejects it.
    /// <para>
    /// A blank <paramref name="token"/> reuses the token already stored in the variable, so a tool can be
    /// added or the read-only setting changed without pasting the token again.
    /// </para>
    /// </summary>
    /// <param name="readOnly">True: GitHub's server offers its read tools only, so the agents can read
    /// issues, pull requests and code but cannot push, merge, or edit anything.</param>
    public async Task<Report> AddAsync(string token, IReadOnlySet<Tool> targets, string? kiloPath,
                                       string? openCodePath, bool readOnly = false, bool verifyWithGitHub = true,
                                       CancellationToken ct = default)
    {
        var lines = new List<string>();
        var storedToken = _env.Get(EnvVar);
        var useStored = string.IsNullOrWhiteSpace(token) && !string.IsNullOrEmpty(storedToken);
        if (useStored) token = storedToken!;
        if (FormatProblem(token) is { } problem) return new Report(false, [problem]);
        if (targets.Count == 0) return new Report(false, ["Choose at least one tool to add GitHub authentication to."]);
        token = token.Trim();

        if (verifyWithGitHub)
        {
            var check = await CheckAsync(token, ct).ConfigureAwait(false);
            if (check.Reachable && !check.Valid)
                return new Report(false, [check.Message + " Nothing was changed."]);
            lines.Add(check.Message + (check.Reachable ? "" : " Continuing without that check."));
        }

        if (useStored)
        {
            lines.Add($"Using the token already stored in {EnvVar}.");
        }
        else
        {
            if (_env.Set(EnvVar, token) is { } failure)
                return new Report(false, [..lines, $"Could not store the token in {EnvVar}: {failure} Nothing was changed."]);

            lines.Add(_env.CanPersist
                ? (string.IsNullOrEmpty(storedToken)
                    ? $"Token saved in your user environment variable {EnvVar}."
                    : $"Token saved in {EnvVar} (replaced the value that was there).")
                : $"Token set for this session only. On this system, also add {EnvVar} to your shell profile.");
        }
        lines.Add("GitHub access: " + GitHubMcp.ReadOnlyNote(readOnly) + ".");

        var ok = true;
        var succeeded = new HashSet<Tool>();
        foreach (var tool in targets.OrderBy(t => t))
        {
            var (toolOk, message) = ApplyTo(tool, kiloPath, openCodePath, readOnly);
            ok &= toolOk;
            if (toolOk) succeeded.Add(tool);
            lines.Add(message);
        }

        lines.Add("Restart the tools you chose, and any terminal opened earlier, so they pick up the variable.");
        return new Report(ok, lines) { Succeeded = succeeded };
    }

    /// <summary>Removes the GitHub server from the chosen tools and, optionally, the stored token.</summary>
    public Report Remove(IReadOnlySet<Tool> targets, string? kiloPath, string? openCodePath, bool deleteToken)
    {
        var lines = new List<string>();
        var ok = true;
        var succeeded = new HashSet<Tool>();
        foreach (var tool in targets.OrderBy(t => t))
        {
            var (toolOk, message) = RemoveFrom(tool, kiloPath, openCodePath);
            ok &= toolOk;
            if (toolOk) succeeded.Add(tool);
            lines.Add(message);
        }

        if (deleteToken)
        {
            if (_env.Set(EnvVar, null) is { } failure) { ok = false; lines.Add($"Could not remove {EnvVar}: {failure}"); }
            else lines.Add($"{EnvVar} removed from your user environment.");
        }
        return new Report(ok, lines) { Succeeded = succeeded };
    }

    private (bool Ok, string Message) ApplyTo(Tool tool, string? kiloPath, string? openCodePath, bool readOnly)
    {
        switch (tool)
        {
            case Tool.Kilo:
            {
                var r = _kilo.ApplyGitHubAuth(kiloPath ?? "", readOnly);
                return (r.Ok, "Kilo: " + r.Message);
            }
            case Tool.OpenCode:
            {
                var r = _opencode.ApplyGitHubAuth(openCodePath ?? "", readOnly);
                return (r.Ok, "OpenCode: " + r.Message);
            }
            default:
                return ApplyToClaude(readOnly);
        }
    }

    private (bool Ok, string Message) RemoveFrom(Tool tool, string? kiloPath, string? openCodePath)
    {
        switch (tool)
        {
            case Tool.Kilo:
            {
                var r = _kilo.RemoveGitHubAuth(kiloPath ?? "");
                return (r.Ok, "Kilo: " + r.Message);
            }
            case Tool.OpenCode:
            {
                var r = _opencode.RemoveGitHubAuth(openCodePath ?? "");
                return (r.Ok, "OpenCode: " + r.Message);
            }
            default:
                return RemoveFromClaude();
        }
    }

    // ---- Claude Code -------------------------------------------------------------------

    private (bool Ok, string Message) ApplyToClaude(bool readOnly)
    {
        if (!_claude.IsInstalled)
            return (false, "Claude Code: the claude program was not found (a native claude.exe is needed), so nothing was added.");

        var def = GitHubMcp.Definition;
        var headers = new Dictionary<string, string> { ["Authorization"] = GitHubMcp.ClaudeBearerReference };
        if (readOnly) headers[GitHubMcp.ReadOnlyHeader] = "true";
        var mode = GitHubMcp.ReadOnlyNote(readOnly);
        var existing = _claude.GetMcp(GitHubMcp.Id);

        if (!existing.Exists)
        {
            var added = _claude.AddHttpMcp(GitHubMcp.Id, def.Url, headers);
            return (added.Ok, "Claude Code: " + added.Message + (added.Ok ? ", " + mode : "") + ".");
        }

        var isUser = existing.Scope.Contains("User", StringComparison.OrdinalIgnoreCase);
        var isGitHub = string.Equals(existing.Url.TrimEnd('/'), def.Url.TrimEnd('/'), StringComparison.OrdinalIgnoreCase);
        if (!isUser || !isGitHub)
            return (false, $"Claude Code: a different \"github\" server is already defined ({(existing.Scope.Length > 0 ? existing.Scope : "unknown scope")}); it was not changed.");

        var sameCredential = existing.Authorization == GitHubMcp.ClaudeBearerReference;
        var sameMode = readOnly == string.Equals(existing.ReadOnly, "true", StringComparison.OrdinalIgnoreCase);
        if (sameCredential && sameMode)
            return (true, $"Claude Code: GitHub server already set up ({mode}).");

        // Same GitHub server, different credential or read-only setting: Claude Code has no
        // "edit", so it is removed and added again with the reference and the chosen setting.
        var removed = _claude.RemoveMcp(GitHubMcp.Id);
        if (!removed.Ok) return (false, "Claude Code: " + removed.Message);
        var re = _claude.AddHttpMcp(GitHubMcp.Id, def.Url, headers);
        var what = sameCredential ? "switched to " + mode : "updated to read the token from " + EnvVar + ", " + mode;
        return (re.Ok, "Claude Code: " + (re.Ok ? "GitHub server " + what + "." : re.Message));
    }

    private (bool Ok, string Message) RemoveFromClaude()
    {
        if (!_claude.IsInstalled) return (false, "Claude Code: the claude program was not found.");
        var existing = _claude.GetMcp(GitHubMcp.Id);
        if (!existing.Exists) return (true, "Claude Code: no GitHub server to remove.");

        var ours = existing.Scope.Contains("User", StringComparison.OrdinalIgnoreCase)
                   && string.Equals(existing.Url.TrimEnd('/'), GitHubMcp.Definition.Url.TrimEnd('/'), StringComparison.OrdinalIgnoreCase)
                   && existing.Authorization == GitHubMcp.ClaudeBearerReference;
        if (!ours) return (true, "Claude Code: the GitHub server was set up by you, so it was left in place.");

        var removed = _claude.RemoveMcp(GitHubMcp.Id);
        return (removed.Ok, "Claude Code: " + removed.Message + ".");
    }
}
