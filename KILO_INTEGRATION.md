# Kilo Code integration

LlamaLauncher can point the **Kilo CLI** (`@kilocode/cli`) at the model you load, the same way it
already does for OpenCode and Claude Code. This page records what was built, what it was checked
against, and what is not covered. Every claim carries one of the status labels in
[Verification status](#verification-status).

## Target version

| | |
|---|---|
| Kilo | **CLI `@kilocode/cli` 7.8.40** (a descendant of OpenCode), the version installed on the development machine. The compatibility fixes of 2026-12-03 were checked against the **7.8.43** source. |
| LlamaLauncher base | v2.8 source (`LlamaLauncher-main.zip`) |
| Runtime | .NET 8, Avalonia 11.2.1 |

The **Kilo VS Code extension is not what this integrates with** and was not installed, so nothing
here is verified against it. Other Kilo versions are untested; see [Limitations](#limitations).

## What it does

1. **Provider and model.** Loading a profile (or **Apply now** in Setup) writes a `llama-local`
   provider into the Kilo config (`@ai-sdk/openai-compatible`, `http://<host>:<port>/v1`) with the
   profile alias as a model, `tool_call: true`, and `limit.context` / `limit.output`
   (output = context / 4, clamped to 4,096 to 32,768, an existing user value is kept). With
   *Set the model and context…* on, `model` and `small_model` point at it, and so does
   `agent.<name>.model` for Kilo's primary agents (code, plan, ask, debug, orchestrator); see
   [Why agent models are set](#why-agent-models-are-set). LlamaLauncher's own provider also gets
   `options.timeout: false` unless a timeout is already set (see [Request timeout](#request-timeout)).
2. **Vision.** `attachment` and `modalities.input` follow the profile's image-input setting.
3. **MCP servers.** The same ten curated servers as OpenCode (the **Agent tools** list). Checked
   ones are added or enabled, unchecked ones are disabled and never deleted. Both Kilo layouts
   are handled (see [Config layouts](#config-layouts)). Environment references stay as
   `{env:NAME}`; secrets are never resolved into the file. When Kilo runs on this PC (the config
   is not inside `\\wsl$` / `\\wsl.localhost`), the result message warns about ticked local servers
   whose command (`roslyn-mcp`, `dnx`, `npx`) is not on the PATH a new terminal gets, and about the
   GitHub server when `GITHUB_PERSONAL_ACCESS_TOKEN` is not set. Kilo lists those servers as
   *failed*. This is a check made while writing, not a live status display.
4. **YOLO-DANGEROUS** (off by default, asks for confirmation). Writes a `permission` block setting
   every Kilo permission name to `allow`. Unchecking removes the block only if it is still exactly
   the YOLO block.
5. **Granular permissions** (approved feature, see [Features](#feature-tracking)). One row per
   tool in Setup: *leave as is*, `allow`, `ask`, `deny`. *Leave as is* never touches that tool.
   A tool that already has pattern rules (`{"git *": "allow"}`) is not overwritten. Ignored while
   YOLO is on. Read-only agents (plan, ask) keep their own deny rules, because Kilo evaluates
   those after the global block.
6. **Validation by Kilo itself.** Before anything is written, the candidate config is checked by
   `kilo config check` against a throw-away copy in a temp folder. If Kilo rejects it, nothing is
   written and Kilo's message is shown (secrets and temp paths removed). If Kilo is not installed
   the config is still written, and the message says it was not validated.

## Config locations and precedence

| What | Where |
|---|---|
| Kilo config LlamaLauncher edits | The path in **Setup → Kilo**. *Use default* resolves: `KILO_CONFIG_DIR`, else `XDG_CONFIG_HOME/kilo`, else `~/.config/kilo`. In that folder it picks the existing file Kilo loads **last** (so its values win); with none, a new `kilo.jsonc` in the global folder (the name Kilo creates itself) or `kilo.json` in a `KILO_CONFIG_DIR`. |
| LlamaLauncher settings | `llama-models.json` (see README, *Where settings are stored*). New fields: `KiloConfigPath`, `SyncKiloOnLoad` (default on), `KiloYoloDangerous`, `KiloPermissions`. |
| Backups | `<config>.llamalauncher.bak` (the original, made once, before the first change) and `<config>.llamalauncher.prev` (the file as it was before the latest write). |

Kilo merges several config files, and a later file overrides the keys of an earlier one. Load
order, from Kilo 7.8.43's config loader (`packages/opencode/src/config/config.ts`):

| Folder | Files, in load order (last wins) |
|---|---|
| Global (`~/.config/kilo`) | `config.json`, `kilo.json`, `kilo.jsonc`, `opencode.json`, `opencode.jsonc` |
| `KILO_CONFIG_DIR`, `.kilo`, `.kilocode` | `kilo.jsonc`, `kilo.json`, `opencode.jsonc`, `opencode.json` |

`KILO_CONFIG_DIR` loads after the global folder. The two folders use opposite orders for
`kilo.json` / `kilo.jsonc`. Earlier versions of LlamaLauncher assumed `kilo.json` always wins and
preferred it, but in the global folder `kilo.jsonc` (which Kilo creates and writes to itself)
loads later. A `model` or `mcp` key there silently replaced LlamaLauncher's. Every sync now names
any later file that sets `model`, `small_model`, `provider`, `agent`, `mcp` or `permission`
(*"WARNING: Kilo loads … after this file"*). A project-level `.kilo/kilo.jsonc` can still override
the global file and is not checked, because it depends on the folder Kilo starts in. The sync is
blank-path = off, like the other two tools.

## Why agent models are set

Kilo's TUI chooses the model for the current agent in this order (`packages/tui/src/context/local.tsx`,
Kilo 7.8.43): a model picked in this session, then the agent's `model` from the config, then the
model **remembered from the last time a model was picked for that agent** (saved in Kilo's
`model.json` state file), and only then the top-level `model`. So once a model was picked in Kilo
(a Kilo gateway model, or an earlier local one), writing only the top-level `model` changed
nothing. Kilo kept talking to the remembered model, and llama-server never saw a request.

LlamaLauncher therefore sets `agent.<name>.model` for code, plan, ask, debug and orchestrator. When
an agent has a configured model, Kilo keeps an in-session pick for that session only and does not
save it, so switching models inside Kilo still works. An agent whose model you set to another
provider (for example `anthropic/...`) is left alone and named in the result message. An agent
marked disabled is skipped. An existing `build` entry is updated instead of adding `code`, because
Kilo renames `build` to `code` and two entries would overwrite each other. Subagents (general,
explore) follow the agent that starts them; title and summary use `small_model`.

## Request timeout

Kilo aborts a request when no response byte arrives within `options.timeout` (default 300,000 ms).
llama-server sends nothing until it has processed the prompt, and a long agent context on a local GPU
can take longer than five minutes. That shows up as a request with prompt processing and no output.
LlamaLauncher's own provider gets `"timeout": false`. A timeout you set yourself, and providers you
created, are not changed.

## Config layouts

Verified against Kilo 7.8.40 with the real binary:

- The legacy **`provider`** key is accepted. The newer **`providers`** key is **rejected**
  ("Unrecognized key") even though Kilo's published schema lists it. LlamaLauncher therefore
  writes `provider`, and refuses to edit a file that uses only `providers`, leaving it untouched.
- `mcp.<name>` with `enabled`, and `mcp.servers.<name>` with `disabled`, are both accepted. Kilo
  normalizes the second form. LlamaLauncher writes only the keys valid for the layout it found.
- `supportsToolCalls` (OpenCode's key) is silently ignored by Kilo; the real key is `tool_call`.
  This is why Kilo has its own sync service instead of reusing OpenCode's.
- `permission` accepts `allow` / `ask` / `deny` per tool name, or pattern maps. `edit` governs
  Kilo's write tool too: a `write` rule did **not** stop a `write` tool call, so Setup has one
  *Edit and write files* row and no separate `write` row.

## Architecture

```
MainViewModel ──► KiloSyncService ──► AtomicFile (temp file + rename, .bak/.prev)
   │                    │
   │                    ├─► KiloCli.CheckConfig ──► kilo config check (temp dir, KILO_CONFIG_DIR)
   │                    ├─► KiloPermissions (tool list, YOLO key list)
   │                    ├─► OpenCodeSyncService.ApplyMcp / ApplyVision (shared, behaviour-identical)
   │                    └─► SecretMask (never log/show credentials)
   └─► SetupWindow Kilo card, MainWindow Kilo status + "Apply tools to Kilo now"
```

- `Services/KiloSyncService.cs`: model, provider, MCP, permissions, atomic commit.
- `Services/KiloCli.cs`: locates the executable and runs `--version` and `config check`.
  On Windows it uses the native `kilo.exe` inside the npm package, because the `kilo.cmd` shim
  needs `node` on `PATH`, which a desktop app may not inherit.
- `Services/KiloPermissions.cs`, `Services/SecretMask.cs`, `ViewModels/KiloPermissionOption.cs`.
- Shared code touched: `OpenCodeSyncService.ApplyMcp` was split so its loop is reusable;
  behaviour is unchanged (see [Regression](#regression-of-existing-tools)). No Kilo-specific
  assumption lives in shared code.

## Using it

1. **⚙ Setup → Kilo**: click *Use default* (or *Browse*). The line under the path shows the Kilo
   CLI version found.
2. Leave *Set the model and context in the Kilo config when a model loads* checked.
3. Optionally tick MCP servers on the main window, and set tool permissions in Setup.
4. **Load** a model (the confirmation lists what will be written), or press **Apply now** /
   **Apply tools to Kilo now**.
5. Start `kilo` (it reads config at startup) and pick `llama-local/<alias>`.

## Dependencies

Kilo CLI 7.8.40 (optional: without it everything works but is not validated by Kilo), Node.js
for the `npx` MCP servers, a running llama-server at the profile's host and port.
The test project additionally uses xUnit 2.9.2 and Avalonia.Headless.XUnit 11.2.1.

## Security notes

- API keys, tokens and `{env:…}` values are never written to the UI, log or error messages
  (`SecretMask`); `{env:NAME}` references are preserved, never expanded.
- **Never run `kilo debug config`**: Kilo 7.8.40 prints resolved secrets there. LlamaLauncher does
  not use it.
- Kilo's own permission mechanism is not weakened except by the explicit, confirmed YOLO option.

## Limitations

- Only the **Kilo CLI 7.8.40** was examined. A different Kilo major version may use other keys.
- A `.jsonc` config that contains comments loses them when rewritten as JSON (the original is
  kept in `.llamalauncher.bak`, and the message says comments were found).
- A file that mixes flat `mcp` entries and an `mcp.servers` object is only handled by the first
  layout found.
- Kilo's **LSP** settings are not managed: Kilo's LSP behaviour could not be verified (no language
  server was installed), so nothing is written for it.
- Only Windows was exercised. The non-Windows lookup of the `kilo` executable is untested.
- Project-level Kilo config can override the global file LlamaLauncher edits.
- Kilo treats a `kilo.json` in the folder it starts in, or any folder above it, as a project config, even when it is also the `KILO_CONFIG_DIR` file, and skips MCP servers whose headers use `{env:...}` there. LlamaLauncher can't know where you start Kilo, so the GitHub step only names the folder to avoid.

## Troubleshooting

| Symptom | Cause / fix |
|---|---|
| "Kilo CLI not found; config was not validated" | Kilo isn't on `PATH` and not in the npm global folder. The config is still written. |
| "Unrecognized key …" | Kilo rejected the config; nothing was written. The message names the key. |
| "uses the newer `providers` layout" | The file only has `providers`; Kilo 7.8.40 rejects that key. Convert it to `provider`, or leave Kilo sync off. |
| Kilo ignores the new model / llama-server gets no request | Restart Kilo. Look for a *"WARNING: Kilo loads … after this file"* line in the log: a later file (often `kilo.jsonc`) sets `model`; use *Use default*. Check a project `.kilo/kilo.jsonc` and any agent named in *"except ones you set to another model"*. |
| A request shows prompt processing, then nothing | Older configs: Kilo's 5-minute first-byte timeout; load the model again so `timeout: false` is written. A thinking model can also spend its whole `limit.output` thinking; Kilo then warns that the response may be incomplete. |
| MCP servers listed as *failed* | The sync log names ticked servers whose command is missing on this PC (`roslyn-mcp`, `dnx` needs the .NET 10 SDK, `npx` needs Node.js) and a missing `GITHUB_PERSONAL_ACCESS_TOKEN`. A terminal opened before a tool or variable was added does not see it: open a new one. First runs of `npx` servers download packages and can exceed the timeout once. |
| *Config Warning: Skipped MCP "github": variable references are not allowed in project MCP headers* | Kilo was started in the folder that holds this config (or a folder inside it), so it also read the file as a project config, where `{env:...}` in headers is not allowed. Move the config to a folder of its own (point `KILO_CONFIG_DIR` and Setup at it) and start Kilo in your project folder. Kilo's own loader in 7.8.40 does this; `kilo config check`, run in the folder you start Kilo in, shows the warning. |
| `npx` servers *failed* with "MCP error -32000: Connection closed" although `npx` works in a terminal | A Windows PATH entry has a stray double quote (for example `C:\Program Files\dotnet"`). `cmd.exe` merges every entry up to the next quote into one, so it can't find `node` or `npx`. The sync log names the entry; remove the quote, then restart the terminal and Kilo. |
| Setup path not what Kilo reads | You set `KILO_CONFIG_DIR`; use *Use default* so both agree. |
| Restore a previous state | Copy `<config>.llamalauncher.bak` (original) or `.prev` (before last write) back. |

## Verification status

Labels: **Verified (real Kilo)** = run against the installed Kilo 7.8.40;
**Verified (automated)** = unit tests, no real Kilo; **Not tested**; **Unsupported**; **Unverified**.

| Area | Status | How |
|---|---|---|
| Kilo detection and version | Verified (real Kilo) | `KiloRealCliTests` |
| `kilo config check` accepts good / rejects bad configs | Verified (real Kilo) | `KiloRealCliTests` |
| Model registered with limits, `tool_call`, vision | Verified (real Kilo) | `kilo models`/`debug` output parsed |
| Existing user settings survive a sync, Kilo still loads the file | Verified (real Kilo) | |
| MCP connect / disable (good server connected, broken one failed, disabled shown) | Verified (real Kilo) | `kilo mcp list` |
| `mcp.servers` layout understood by Kilo | Verified (real Kilo) | |
| Granular permissions reach Kilo's resolved agent rules; plan/ask stay read-only | Verified (real Kilo) | |
| YOLO on / off | Verified (real Kilo) | resolved rules |
| Request reaches `/v1/chat/completions` with the alias, tool definitions sent | Verified (real Kilo + fake server) | `KiloEndToEndTests` |
| `edit` allow/deny governs file writes; `write` rule does not | Verified (real Kilo + fake server) | |
| Model / provider / backup / idempotence / refusal / secrets / atomic writes logic | Verified (automated) | `KiloSyncServiceTests` (35) |
| OpenCode and Claude Code output unchanged | Verified (differential) | [Regression](#regression-of-existing-tools) |
| Setup window renders with the Kilo card; a chosen permission reaches the view model | Verified (automated, headless render) | `UiSmokeTests` |
| Built app starts, stays up, closes cleanly (isolated config) | Verified (real app, manual run) | |
| Load-model flow with Kilo (confirmation dialog, `SyncKiloForAsync` wiring) | **Not tested** | needs a real llama-server load |
| Against a real llama-server (not the fake endpoint) | **Not tested** | |
| Kilo settings (`KiloConfigPath`, `SyncKiloOnLoad`, YOLO, `KiloPermissions`) survive save/load; a v2.8 config loads with Kilo defaults | Verified (automated) | `KiloSettingsPersistenceTests` |
| Setup window edits saved to disk on close | **Not tested** | only the view-model side and the file round trip are covered |
| Kilo LSP management | **Unverified**, not implemented | no LSP installed |
| Kilo VS Code extension | **Unsupported** | not the installed product |
| Linux / macOS | **Not tested** | |
| Other Kilo versions | **Unverified** | |
| Config load order, agent model precedence, `options.timeout`, MCP schema and Windows `npx` spawning (via `cross-spawn` in MCP SDK 1.32.1) | Verified (Kilo 7.8.43 **source review**) | Read from the tagged source on 2026-12-03; not run against a real Kilo binary |
| Agent models, timeout, file precedence, shadow warning, MCP warnings | Verified (automated) | `KiloCompatibilityTests`, `KiloSyncServiceTests.DefaultPath` |
| Kilo accepts `agent.<name>.model` and `options.timeout: false` from `kilo config check` | **Not tested** | rerun `KiloRealCliTests` on a machine with Kilo |

### Regression of existing tools

The original v2.8 source was extracted untouched; a harness ran 14 OpenCode and Claude Code
scenarios (new file, existing file, MCP flat and `servers` layouts, vision, YOLO, restore,
malformed input, jsonc, alias rules) through both the original and the modified services and
compared every output file and message: **0 differences**. A deliberately mutated copy was
detected (5 files differ), so the comparison is able to fail. This harness lives outside the repo.

### Running the tests

```
dotnet test tests/LlamaLauncher.Tests
```

The Kilo tests are in `KiloSyncServiceTests` (sync service, including default paths),
`KiloCompatibilityTests`, `KiloRealCliTests` (real Kilo), `KiloEndToEndTests`,
`KiloSettingsPersistenceTests` and `UiSmokeTests`; GitHub authentication has its own (see GITHUB_AUTH.md).
`dotnet test` prints the current count, so it isn't repeated here. The real-Kilo and end-to-end tests
are reported as skipped when Kilo is not installed, and the ones that start an MCP fixture are also
skipped when `node` isn't on PATH. With both installed they take about 1.5 minutes.

## Feature tracking

New Kilo features with no OpenCode/Claude equivalent need approval before implementation.

| Feature | Status |
|---|---|
| Provider/model, vision, MCP, YOLO, Kilo-side validation | Parity with existing tools (no approval needed) |
| Granular per-tool permissions | **Approved, implemented** |
| Live MCP status in the UI | Proposed, **rejected** (not implemented) |
| Model connectivity test (`kilo roll-call`) | Proposed, **rejected** |
| Sampling parameters to Kilo | Proposed, **rejected** |
| Per-agent model selection | Proposed, **rejected** |
| Instructions / rules management | Proposed, **rejected** |
| Kilo LSP management | Proposed, **rejected**; also unverifiable here (Kilo reported no C# diagnostics in two probes) |
| GitHub authentication for Kilo, OpenCode and Claude Code | Requested by the user, **implemented** (see GITHUB_AUTH.md) |

## Development checklist

- [x] Inspect installed Kilo, derive the schema from the real binary
- [x] Back up before modify, atomic write, validate before write
- [x] No secrets in UI, log, errors
- [x] Existing OpenCode / Claude behaviour preserved (differential check)
- [x] Approved feature implemented; unapproved ones not
- [x] Real-Kilo, end-to-end and UI tests
- [ ] Exercise the Load flow against a real llama-server
- [ ] Re-verify after a Kilo upgrade (rerun `KiloRealCliTests`)
