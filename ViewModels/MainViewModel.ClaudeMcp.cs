using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using LlamaLauncher.Mvvm;
using LlamaLauncher.Services;

namespace LlamaLauncher.ViewModels;

/// <summary>
/// "Apply tools to Claude Code now" under Agent tools: adds the ticked MCP servers to Claude Code's
/// user scope (see <see cref="ClaudeMcpSync"/>). Independent of the Claude Code local-model sync in
/// Setup, so it also works when Claude Code keeps using Anthropic's models.
/// </summary>
public sealed partial class MainViewModel
{
    private ClaudeCli? _claudeCliForTools;
    private ClaudeCli ClaudeCliForTools => _claudeCliForTools ??= new ClaudeCli();

    /// <summary>Lets tests supply a Claude CLI that does not touch the real Claude Code.</summary>
    internal void UseClaudeCliForTools(ClaudeCli cli)
    {
        _claudeCliForTools = cli;
        OnPropertyChanged(nameof(ClaudeCodeCliFound));
        ApplyClaudeToolsCommand.RaiseCanExecuteChanged();
    }

    private RelayCommand? _applyClaudeToolsCommand;
    public RelayCommand ApplyClaudeToolsCommand => _applyClaudeToolsCommand ??=
        new RelayCommand(_ => _ = ApplyClaudeToolsAsync(), _ => !_applyingClaudeTools && ClaudeCodeCliFound);

    /// <summary>A native Claude Code CLI was found, so the button is shown.</summary>
    public bool ClaudeCodeCliFound => ClaudeCliForTools.IsInstalled;

    private bool _applyingClaudeTools;

    internal async Task ApplyClaudeToolsAsync()
    {
        if (_applyingClaudeTools) return;
        _applyingClaudeTools = true;
        ApplyClaudeToolsCommand.RaiseCanExecuteChanged();
        try
        {
            PersistSettings();
            var enabled = new HashSet<string>(McpServers.Where(o => o.IsEnabled).Select(o => o.Id),
                                              StringComparer.OrdinalIgnoreCase);
            var proceed = ConfirmConfigSync is null ||
                          await ConfirmConfigSync("Claude Code user-scope MCP servers (through the claude CLI)",
                                                  "Claude Code (MCP servers only; model and settings.json unchanged)\n" +
                                                  DescribeFeatures().Split('\n')[0]);
            if (!proceed)
            {
                AppendLog("Claude Code: tools update skipped (declined).");
                return;
            }

            var sync = new ClaudeMcpSync(ClaudeCliForTools);
            var result = await Task.Run(() => sync.Apply(McpCatalog.All, enabled));
            AppendLog("Claude Code: " + SecretMask.Mask(result.Message));
        }
        catch (Exception ex)
        {
            AppendLog($"Claude Code: tools update failed: {SecretMask.Mask(ex.Message)}");
        }
        finally
        {
            _applyingClaudeTools = false;
            ApplyClaudeToolsCommand.RaiseCanExecuteChanged();
        }
    }
}
