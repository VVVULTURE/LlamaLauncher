# GitHub authentication for Kilo, OpenCode and Claude Code

**⚙ Setup → Add GitHub authentication** gives Kilo, OpenCode and/or Claude Code access to your GitHub
issues, pull requests and repositories through GitHub's official MCP server
(`https://api.githubcopilot.com/mcp/`). You create a token on GitHub, paste it once, tick the tools you
want, choose whether access is read-only, and press **Add / update**.

## Which token

| | |
|---|---|
| Recommended | **Fine-grained personal access token** (`github_pat_…`) limited to the repositories the agents should see, with an expiry date. Allow **Contents**, **Issues** and **Pull requests**: *Read-only* if the agents should only look, *Read and write* if they should change things. GitHub recommends fine-grained tokens for its MCP server. With one, the server shows every tool and GitHub's API refuses the calls the token is not allowed to make. |
| Also accepted | A **classic token** with the **`repo`** scope (add `read:org` for organization access). The *Create a classic token* button opens `github.com/settings/tokens/new` with those scopes pre-filled. It reaches **every** repository your account can, read and write, so prefer a fine-grained token. |
| Not suitable | OAuth/app tokens (`gho_…`, `ghu_…`, `ghs_…`). The card warns about them. |

LlamaLauncher cannot create a token for you: GitHub only issues tokens to a signed-in browser session.

## What happens when you press *Add / update*

1. The token is checked for plausible format, then GitHub is asked who it belongs to (`GET /user`). A
   rejected token stops everything: nothing is changed. If GitHub cannot be reached, it carries on and says so.
   A classic token without `repo` gets a warning.

> Kilo and OpenCode in YOLO-DANGEROUS mode run every tool, including GitHub's write tools, without asking.
> Whatever the token allows, the agent can do. Keep the token as narrow as the job.
2. The token is stored **once**, in the per-user environment variable `GITHUB_PERSONAL_ACCESS_TOKEN`
   (Windows: `HKCU\Environment`). If a value was already there, the message says it was replaced.
3. Each ticked tool gets a GitHub server that only **references** that variable:

| Tool | Where | What is written |
|---|---|---|
| Kilo | the Kilo config path in Setup | `mcp.github`, remote, `Authorization: Bearer {env:GITHUB_PERSONAL_ACCESS_TOKEN}`; validated by `kilo config check` before writing |
| OpenCode | the opencode.json path in Setup | the same entry; a one-time `.llamalauncher.bak` copy is made |
| Claude Code | your user scope, through `claude mcp add-json` | header `Bearer ${GITHUB_PERSONAL_ACCESS_TOKEN}` |

4. The text box is cleared. **The token is never written to a config file, `llama-models.json`, the app
   log or any message.** Restart the tools (and any terminal opened earlier) so they see the variable.

An existing `github` entry is kept and only its credential is repointed. If it held a pasted token (also
the `{env:ghp_…}` mistake), it is replaced and the message says that any backup copy still contains it.
A `github` entry that is a different kind of server, or defined at another Claude Code scope, is
left alone and reported.

**Read-only GitHub access** (on by default). GitHub's MCP server then offers only its read tools: the agents
can read issues, pull requests, code and Actions runs, but cannot push, merge, comment, or create or edit
anything. It is sent as the `X-MCP-Readonly: true` header (Kilo, OpenCode and Claude Code), or as
`GITHUB_READ_ONLY` for the older local `server-github` entry. Turn it off when the agents should make changes;
the token's own permissions still apply either way. To switch an existing setup, change the switch, leave the
token box empty (the stored token is reused), and press **Add / update**. For Claude Code the server is removed
and added again, because `claude mcp` has no edit command.

**Agent tools tick.** Loading a model (or *Apply tools*) turns on exactly the MCP servers ticked under
**Agent tools** on the main window and switches the rest off in Kilo and OpenCode. So when the GitHub server is
added to Kilo or OpenCode, the card also ticks **GitHub (issues, PRs, repos)** there; otherwise the next load
would switch it off again. The tick is shared, so a synced Kilo and OpenCode both get the server.

**Remove from ticked tools** removes the entry this app wrote (an entry you customised is left in place). When
no synced Kilo or OpenCode config still uses GitHub, the Agent tools tick is cleared too; otherwise the message
says which tool still uses it.
**Delete stored token** asks first, then deletes the environment variable; tools still referencing it can no
longer log in. The token stays valid on GitHub until you revoke it there.
**Check token** only asks GitHub; it changes nothing.

## Verification status

| Check | Status |
|---|---|
| Real Kilo 7.8.40 resolves the `{env:…}` header and sends the real token (fake MCP server records it) | Verified (real Kilo) |
| Real OpenCode 1.19.5 does the same | Verified (real OpenCode) |
| Real Claude Code 2.1.336 stores `${…}` as a reference, sends the real token, `mcp get`/`remove` work | Verified (real Claude Code) |
| Per-user environment variable persists for new processes and can be deleted (throw-away name) | Verified (real Windows) |
| Config rewriting: add, repoint a pasted token, idempotence, `servers` layout, remove, backups, bad input, Kilo rejection | Verified (automated) |
| Token flow: format, 401, unreachable, storage failure, replacement, scopes warning, each tool alone, remove | Verified (automated, fake GitHub API) |
| Read-only switch: header added and removed in Kilo/OpenCode, Claude Code re-added on a switch, stored token reused | Verified (automated) |
| The real GitHub server honouring `X-MCP-Readonly` | **Not tested here** (documented by GitHub) |
| The card renders, buttons enable only with a token and a tool, the add flow clears the token and keeps it out of the log | Verified (automated, headless UI) |
| Against the real api.github.com with a real token | **Not tested** (no token was available to the tests) |
| Real Claude Code `add`/`get` of the actual GitHub URL | Done once by hand on the user's machine, not an automated test |
| Fine-grained tokens | **Not tested here** end to end (GitHub documents them as supported, and recommends them) |
| Linux / macOS | **Not tested**: the variable cannot be saved for you there (the card says to add it to your shell profile) |

## Limitations

- Claude Code is driven through a native `claude.exe` (Windows) or `claude`; the npm `claude.cmd` shim cannot
  be started safely with a JSON argument, so it is reported as "not found".
- Claude Code project or local-scope `github` servers take precedence over the user-scope one added here.
- Programs started before the variable existed keep their old environment until restarted.
- The token sits in your user environment, readable by any program you run as that user; that is the
  trade-off for keeping it out of config files and backups.

## Troubleshooting

| Symptom | Fix |
|---|---|
| GitHub server shows failed / "Authorization header is badly formatted" | The variable is empty in that program's environment: restart it (and its terminal) after adding the token. |
| "GitHub rejected this token" | Expired, revoked or mistyped; create a new one. |
| "a different `github` server is already defined" | Remove or rename it in that tool, then add again. |
| Kilo: *Config Warning: Skipped MCP "github": variable references are not allowed in project MCP headers* | You started Kilo in the folder that holds its config. Keep the config in a folder of its own and start Kilo in your project folder (see KILO_INTEGRATION.md, Troubleshooting). |
| Claude Code "not found" | Install the native Claude Code, or run `claude mcp add-json` yourself with the header shown above. |
