namespace LlamaLauncher.ViewModels;

/// <summary>A coding agent whose config LlamaLauncher can point at the loaded model.</summary>
public enum AgentClient
{
    OpenCode,
    ClaudeCode,
    Kilo
}

/// <summary>
/// One agent config a model load is about to update, shown as a tick box in the
/// "Update coding agents?" dialog so the user can skip it for this load.
/// </summary>
/// <param name="Client">Which agent.</param>
/// <param name="Name">Display name ("OpenCode", "Claude Code", "Kilo").</param>
/// <param name="Path">The config file that will be written.</param>
/// <param name="Summary">What will be written (model, context, tools, YOLO state).</param>
public sealed record AgentSyncTarget(AgentClient Client, string Name, string Path, string Summary);
