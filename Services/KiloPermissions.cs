namespace LlamaLauncher.Services;

/// <summary>
/// The Kilo tool permissions LlamaLauncher can set, and the block YOLO-DANGEROUS writes.
/// Names come from the rule set the installed Kilo (7.8.40) resolves for its agents
/// (<c>kilo debug agent code</c>); they are not copied from OpenCode.
/// </summary>
public static class KiloPermissions
{
    /// <summary>One permission row in Setup.</summary>
    public sealed record Tool(string Key, string Label, string Hint);

    /// <summary>The three actions Kilo accepts for a whole-tool rule.</summary>
    public static readonly IReadOnlyList<string> Actions = ["allow", "ask", "deny"];

    /// <summary>Choice that leaves a tool's entry in kilo.json exactly as it is.</summary>
    public const string NotManaged = "(leave as is)";

    /// <summary>Tools shown in Setup, safest-to-most-sensitive is not implied by the order.</summary>
    public static readonly IReadOnlyList<Tool> Tools =
    [
        new("read", "Read files", "Read file contents."),
        // Verified by running Kilo 7.8.40: its write tool is governed by "edit". A "write" rule did
        // not stop a write tool call, so there is deliberately no separate "write" row here.
        new("edit", "Edit and write files", "Change existing files and create new ones."),
        new("bash", "Run shell commands", "Any command in the terminal."),
        new("glob", "Find files (glob)", "List files by pattern."),
        new("grep", "Search file text (grep)", "Search inside files."),
        new("list", "List folders", "List directory contents."),
        new("webfetch", "Fetch web pages", "Download a URL."),
        new("websearch", "Web search", "Search the internet."),
        new("task", "Run sub-agents", "Start a sub-agent task."),
        new("skill", "Use skills", "Load a skill."),
        new("external_directory", "Reach outside the project", "Touch paths outside the working folder."),
    ];

    /// <summary>
    /// Every permission name that has a non-allow default in Kilo's agent rules, plus the
    /// catch-all. YOLO-DANGEROUS sets each to "allow": the catch-all alone is not enough because
    /// Kilo's specific defaults (for example <c>bash ask</c>) are evaluated after <c>*</c>.
    /// </summary>
    public static readonly IReadOnlyList<string> YoloKeys =
    [
        "*", "read", "edit", "write", "glob", "grep", "list", "bash", "task", "skill", "todowrite",
        "webfetch", "websearch", "external_directory", "doom_loop", "question",
        "kilo_memory_recall", "kilo_memory_save", "recall"
    ];

    public static bool IsValidAction(string? action)
        => action is not null && Actions.Contains(action, StringComparer.Ordinal);

    public static bool IsKnownTool(string key) => Tools.Any(t => t.Key == key);
}
