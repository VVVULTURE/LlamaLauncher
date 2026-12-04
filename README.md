# Llama Launcher

An **Avalonia (.NET 8)** desktop app for managing per-model `llama-server` launch
configurations. It scans your models folder, stores a JSON config of named
profiles, lets you view/edit/save/load those settings, starts `llama-server`
with the right flags for whichever profile you pick, and mirrors every profile
into a **native llama.cpp `config.ini` preset** so you can also launch straight
from `llama-server` without the app.

Avalonia replaces the original WPF UI, so the app runs on **Linux, Windows and
macOS** from a single `net8.0` build.

![CI](https://github.com/theJaraxleNUKE/LlamaLauncher/actions/workflows/ci.yml/badge.svg)
[![License: MIT](https://img.shields.io/badge/License-MIT-blue.svg)](LICENSE)
![.NET](https://img.shields.io/badge/.NET-8.0-512BD4)

## Download & install

Grab the latest build from the [Releases](https://github.com/theJaraxleNUKE/LlamaLauncher/releases)
page:

- **Windows** — run `LlamaLauncher-<ver>-setup.exe` (installs to Program
  Files, adds a Start-menu entry), or use the portable `…-win-x64-portable.exe`.
- **Linux** — install the `.deb`
  (`sudo apt install ./llama-launcher_<ver>_amd64.deb`) for a menu entry,
  or extract the `.tar.gz` and run `./LlamaLauncher`.
- **macOS** — build from source for now (see [PACKAGING.md](PACKAGING.md)).

### First-time setup on Windows

LlamaLauncher drives `llama-server`, so a new PC also needs llama.cpp and a few tools.
[`packaging/windows/install-prerequisites.ps1`](packaging/windows/install-prerequisites.ps1)
installs everything except the models:

- **llama.cpp** (prebuilt Windows release) into `C:\llama`, with NVIDIA's CUDA runtime
  libraries (cudart, cuBLAS). It picks CUDA 13 or 12 from what your driver supports, or Vulkan
  when there's no NVIDIA card. No CUDA Toolkit is needed.
- The **Visual C++ runtime** llama.cpp needs, and an empty `C:\llama\models` folder.
- **Agent tools**: Git, Node.js LTS, the .NET 10 SDK, OpenCode and the Roslyn MCP server
  (`roslyn-mcp`), which cover the servers in the [Agent tools](#opencode-agent-tools-mcp-servers--lsp) list.

Download the script, then in PowerShell:

```powershell
powershell -ExecutionPolicy Bypass -File .\install-prerequisites.ps1 -InstallLauncher
```

| Switch | Does |
|---|---|
| `-InstallLauncher` | Also installs the latest LlamaLauncher release (per-user, no admin prompt) |
| `-IncludeClaudeCode`, `-IncludeKilo` | Also installs Claude Code and/or the Kilo CLI |
| `-SkipAgentTools` | Only llama.cpp and the Visual C++ runtime |
| `-InstallDir H:\llama` | Installs somewhere else (then set the path in **⚙ Setup**) |
| `-Backend Cuda13\|Cuda12\|Vulkan\|Cpu` | Forces a llama.cpp build instead of picking one |
| `-Channel Newest` / `-LlamaBuild b12359` | Newest llama.cpp build (pre-releases included) / a specific one |
| `-OpenFirewall` | Allows llama-server's port (8080) on Private and Domain networks, for other PCs or WSL (run as administrator) |
| `-AddToPath` | Puts `C:\llama` on your PATH |

It doesn't install NVIDIA drivers; it reads them with `nvidia-smi` and tells you if yours is
missing or too old. Run it again any time to update llama.cpp: the previous build is kept in
`C:\llama\previous-build`, and a running `llama-server` is stopped only after you confirm.
Afterwards, open **⚙ Setup** and set the models folder to `C:\llama\models`.

Your settings are **not** stored in the install folder — see
[Where settings are stored](#where-settings-are-stored).

### Updates

On startup the app asks GitHub for the latest published release (turn this off with
the **Check at startup** checkbox in **⚙ Setup**, or press **Check for updates** there
any time). When a newer version exists, a banner offers **Upgrade**, **Release notes**,
**Skip this version** and **Later**. Upgrade downloads the file that matches how you
installed, checks it against the size and SHA-256 GitHub publishes, and then:

| Install | What Upgrade does |
|---|---|
| Windows installer | Runs the new setup silently into the same folder (per-user or all-users, as before; all-users shows the UAC prompt), then reopens the app |
| Windows portable exe | Swaps the exe in place and starts the new one |
| Linux `.deb` | Installs it with `pkexec dpkg -i` (password prompt), then reopens the app |
| Linux `.tar.gz` | Unpacks next to the current folder, carries over `llama-models.json` and your other files, swaps folders after the app exits, and reopens it |

Profiles are never overwritten by an upgrade, and a running llama-server is stopped
because the app closes. Builds not made from a release (for example `dotnet run`)
open the release page instead.

## Build from source

Requires the **.NET 8 SDK** (any OS). The first build pulls the Avalonia
packages from NuGet, so it needs internet access once.

```bash
cd LlamaLauncher
dotnet restore
dotnet run
```

On Windows you can also open `LlamaLauncher.csproj` in Visual Studio 2022+
and press F5. On Linux/macOS `dotnet run` (or your IDE of choice) is all you need.

> The seeded `llama-models.json` starts with **no models folder**: pick yours in
> **⚙ Setup → llama.cpp** on first run, and the profiles whose `.gguf` files are in
> it appear. Its llama-server path is a Windows one (`C:\llama\llama-server.exe`); on
> Linux/macOS set the *llama-server*, *opencode.json* and *config.ini* paths there too
> (the server binary has no `.exe`).

## How it works

- On startup it loads `llama-models.json` (next to the built binary, in
  `AppContext.BaseDirectory`) and scans the **models folder** for `*.gguf` files.
- Every profile is a tile in the **Garage** along the bottom: family, quantisation,
  context size and a bar showing whether it fits on your GPU. The bar is an
  **estimate** (file size plus the KV cache for the profile's context, read from the
  GGUF header) until the profile has run; after that it shows the memory actually
  used. Filter by *Fits the card* or *Needs setup*, or search.
- The card sizes come from **⚙ Setup → Graphics cards**. Leave *Detect
  automatically* on to use every GPU `nvidia-smi` reports, or turn it off and list
  your cards: one line per card model (GeForce RTX 20 to 50 series, desktop and
  laptop, plus RTX PRO Blackwell, RTX Ada, RTX A series and Quadro RTX) with how many
  you have, such as *2 × RTX 5060 Ti · 16 GB* or *4 × RTX 6000 Ada · 48 GB*. Add a
  second line for a mixed machine. *Use detected* fills the list from `nvidia-smi`;
  *Other card* takes a memory size for anything not listed. List cards in
  `nvidia-smi` order (by PCI slot). Setup warns when the list doesn't match what
  `nvidia-smi` sees.

### Several GPUs

With two or more GPUs the tune sheet gets a **GPUs** section for each profile:

| Setting | What it does | Passed as |
|---|---|---|
| Use these GPUs | Tick the cards this model runs on (all by default) | `CUDA_VISIBLE_DEVICES` |
| Split mode | *Layer* (default) puts whole layers on each GPU; *Row* splits each layer across GPUs; *None* keeps the model on the main GPU | `-sm` |
| Tensor split | Share per GPU in use, such as `3,1`; blank splits by free memory | `-ts` |
| Main GPU | The GPU that holds everything with *None*, and the scratch buffers with *Row* | `-mg` |

GPUs are numbered as `nvidia-smi` numbers them. When a profile picks GPUs, the app
also sets `CUDA_DEVICE_ORDER=PCI_BUS_ID` so CUDA uses the same numbering (CUDA's own
default puts the fastest card first), and turns the main GPU into its position among
the visible cards for `-mg`. The command preview shows these variables in front of
the command. GPU picking works through CUDA, so it applies to CUDA builds of
llama.cpp.

The fit check adds up the memory of the GPUs a profile uses, counts the CUDA buffers
once per GPU, and with an uneven tensor split stops at whichever card fills first.
Garage tiles show how many GPUs a profile spreads over.

- Any `.gguf` on disk with no profile yet gets a dashed **Set up this model** tile.
- Profiles whose `.gguf` isn't in the models folder stay in `llama-models.json` but
  are **hidden** (the log says how many). Download the file and press
  **Rescan models**, and the profile appears ready to load.
- **Quick tune** on the right edits the common settings (context, KV cache type, GPU
  layers, thinking level, speculative decoding). **Open full tune sheet** slides in
  every flag, grouped into sections, with a memory estimate and the exact
  `llama-server` command line (with a Copy button).
- The round **Load** button in the middle of the cluster starts `llama-server` with
  the selected profile, saving any unsaved edits first. It becomes **Stop** while that
  profile runs, and **Switch** when another one is selected.
- The **Server output** bar at the bottom shows the latest line; click it to open the
  full log over the Garage. **Copy log** puts all of it on the clipboard.

### Live gauges

While the server runs, the cluster shows what it is doing right now:

| Gauge | Source | Updates |
|---|---|---|
| Generation tok/s (centre, with a 60-second trace and your best for the profile) | token counts from llama-server's `/slots` endpoint, then its own end-of-request figure | every 0.5 s (set in Setup) |
| Prompt reading tok/s (left) | prompt tokens read so far, from `/slots` | every 0.5 s |
| GPU load (right) and VRAM in use | `nvidia-smi` | about every second |
| Context filled | tokens in the server's context, from `/slots` | every 0.5 s |
| GPU temperature, board power | `nvidia-smi` | about every second |
| Draft accepted | llama-server's "draft acceptance" log line | when each request finishes |

Between requests the needles drop to zero and the last request's figures stay in
grey. `/slots` is on by default in llama-server; if it is turned off (`--no-slots`)
the speeds appear when each request finishes. The GPU gauges need an NVIDIA card;
VRAM is the whole card's usage, desktop and browser included. With several GPUs every
card is read, and the gauges combine the ones the running model uses (memory and
power added up, load averaged, hottest temperature). Hover the GPU gauge to see each
card on its own. Best speeds and
measured memory are kept in `run-history.json` next to the config (clear it in Setup).

- Whenever the config changes, the app also (re)writes the native
  `config.ini` preset — see below.

## Native llama-server `config.ini` preset

The app keeps a llama.cpp **INI preset** in sync with your profiles (the file
llama-server consumes via `--models-preset`, documented in
[`docs/preset.md`](https://github.com/ggml-org/llama.cpp/blob/master/docs/preset.md)).
This means the same managed profiles can be launched **without** the app:

```bash
llama-server --models-preset "config.ini" --host 0.0.0.0 --port 8080
```

Then request a model by its **`[section]` name** (the JSON `"model"` field in
your API call). Details:

- Each **configured** profile becomes one `[section]`; the section name is the
  model id used in router mode. Keys are llama-server long options with the
  dashes removed (`n-gpu-layers`, `ctx-size`, `cache-type-k`, `spec-type`, …),
  booleans are `1`/`0`, and Flash Attention is `flash-attn = on`.
- The emitted keys mirror exactly what the app passes on the command line, so a
  profile behaves the same whether you **Load** it in the app or start
  llama-server against the INI.
- **Host/port are not written per-section.** In router mode llama-server binds a
  single socket, so pass `--host/--port` on the command line (the file header
  shows the suggested line). Set `load-on-startup = true` under a section if you
  want a model to load automatically.
- The path, and whether to auto-write on save, are set in **⚙ Setup**
  (*llama-server config.ini* row). Blank path = `config.ini` beside
  `llama-models.json` (next to the app when portable, otherwise the per-user
  data folder — see *Where settings are stored*).
  **Write .ini** writes on demand.

## Preloaded config

`llama-models.json` ships with profiles tuned for **16 GB cards** (RTX 5060 Ti,
5070 Ti, 5080 and similar). It's copied next to the binary on build via
`CopyToOutputDirectory=PreserveNewest`, so the profiles are present on first run.
Only profiles whose `.gguf` is in your models folder are listed. They include:

- `gemma-4-12B (128K q8_0)` — safe/recommended Gemma config for 16 GB
- `gemma-4-12B (256K q4_0)` — full native window, lighter KV to fit
- `Qwen3.8-27B IQ3_XXS (160K)`
- `Qwen3.8-27B Q3_K_XL (64K)`
- `Qwen3.8-27B IQ4_XS pure (32K)` — speculation off
- `Qwen3.8-27B MTP IQ4_XS pure (32K)` — MTP draft speculation
- `Qwen3.8-27B Ridge 3.7bpw (96K)` — MTP draft speculation, `spec-draft-n-max 6`
- `Qwen3.8-27B GSQ-RCO IQ3_XXS MTP (144K)` — the longest context that stays fully
  on a 16 GB card, with MTP speculation and image input
- `Qwen3.8-27B Unleashed UD-IQ4_XS (32K, partial offload)` — 54 of its layers on the
  GPU, the rest in system RAM (the file is too big to fit fully alongside context)
- `gemma-4-12B Q8_0 (32K q4_0)` and `Qwen3-14B Q6_K (32K)`
- …plus Qwen2.5-Coder, gpt-oss, Qwen3-Coder-Next and Bonsai profiles

### Loading flags and llama.cpp versions

llama.cpp replaced `--no-mmap` / `--mlock` with `--load-mode` in July 2026 and removed
the old flags in September. The **No mmap** and **Lock in RAM** checkboxes stay the
same; when a model launches, the app runs `llama-server --help` once (re-checked if
the exe changes) and sends whichever form that build accepts:

| No mmap | Lock in RAM | Current builds | Older builds |
|---|---|---|---|
| ✓ | | `--load-mode none` | `--no-mmap` |
| | ✓ | `--load-mode mmap+mlock` | `--mlock` |
| ✓ | ✓ | `--load-mode mlock` | `--no-mmap --mlock` |

### Image input and `{models}`

Vision-capable profiles load their projector (`mmproj`) in system RAM
(`--no-mmproj-offload`), so it doesn't take VRAM from the context. In **Extra
Arguments**, `{models}` stands for your models folder, e.g.
`--mmproj "{models}/mmproj-Qwen3.8-27B-BF16.gguf"`. If that file isn't downloaded,
the model still starts, without image input, and the log says so. Get the
`mmproj` file from the same Hugging Face repo as the model.

Profiles that point at the **same** `.gguf` with different context/KV settings
(like the two Gemma entries) are exactly what profiles are for.

## Requirement mapping

| # | Requirement | Where |
|---|---|---|
| 1 | C#/.NET 8 | `LlamaLauncher.csproj` (`net8.0`) |
| 2 | Cross-platform (Avalonia) UI | `App.axaml`, `MainWindow.axaml` |
| 3 | List models in the models folder | `Services/ModelScanner.cs` + model list |
| 4 | Local JSON of per-model settings | `Services/ConfigService.cs`, `Models/*` |
| 5 | View/edit/save/cancel/load | `ViewModels/MainViewModel.cs`, `ViewModels/ModelConfigViewModel.cs` |
| 6 | Launch server from a profile | `Services/LlamaServerLauncher.cs` |
| 7 | Native llama-server `config.ini` | `Services/PresetIniService.cs` |
| 9 | OpenCode sync (model, MCP, LSP) | `Services/OpenCodeSyncService.cs` |
| 10 | Claude Code sync (model, context window) | `Services/ClaudeCodeSyncService.cs` |
| 8 | Modern look + scan-for-new | instrument-cluster theme, live gauges (`Controls/`, `ViewModels/TelemetryViewModel.cs`), Garage tiles with *Set up this model* |

## Notes

- **Coding agents:** at the top of **⚙ Setup**, switch on only the agents you use
  (OpenCode, Claude Code, Kilo). An agent that is switched off has no path field in
  Setup, no status row on the main window, no GitHub tick box, and is never offered
  when a model loads; its file is left exactly as it is. Configs from earlier versions
  keep every agent that already had a path. When a model loads, an *Update coding
  agents?* dialog lists the picked agents with a tick box each: untick any to skip it
  for that load, or press **Skip all** to change no agent config.
- **OpenCode context sync:** set the *opencode.json* path in **⚙ Setup** and keep
  *Sync context on load* checked. Loading a profile rewrites
  `provider.*.models.<alias>.limit.context` in that file to the profile's context
  size (matched by the profile's **Alias**, e.g. `qwen38-27b`). The file is
  re-serialized as plain JSON — comments are not preserved.
- **OpenCode image input:** OpenCode only sends images (screenshots, pasted pictures)
  to a custom model whose entry declares image input. When a profile's *Extra
  Arguments* load a vision projector (`--mmproj`, `-mm` or `--mmproj-url`, and the file
  exists), the sync also sets `"attachment": true` and adds `"image"` to
  `modalities.input`. For a profile without one, those keys are turned off again if
  present; text-only entries are left as they are. Other modalities you listed are kept.
- **Profiles, not just files:** each entry is a named profile keyed by *Profile
  name*; several profiles can target one `.gguf`. **Duplicate** spins up a
  variant, **Delete** removes one.
- **Sampling toggle:** clear *Emit sampling overrides* to leave the
  `--temp/--top-p/--top-k/--min-p/--presence-penalty` flags (and their INI keys)
  off and let the server/client decide.
- **`0` = server default:** on the integer performance fields (`-np`, `-b`,
  `-ub`, `-t`, `-tb`, `--threads-http`), `0` omits the flag/key so llama-server
  uses its own default.
- The **Extra Arguments** box is appended verbatim on the command line; in the
  INI, long-form `--key value` / `--flag` args are translated to preset keys and
  the raw string is also kept as a comment.
- Only one server runs at a time; loading a new model kills the previous one.
- Vision projector files (`mmproj*.gguf`) are skipped by the scanner.

## Where settings are stored

The app never writes into its install folder, so a normal Program Files install
works without admin rights:

- **Portable / dev** (zip or `dotnet run`, folder writable): `llama-models.json`
  and the generated `config.ini` stay **next to the binary**.
- **Installed**: they live under a per-user data directory —
  `%APPDATA%\LlamaLauncher` (Windows) or `~/.config/LlamaLauncher`
  (Linux/macOS) — seeded on first run from the bundled profiles.

You can always point the *config.ini* path in **⚙ Setup** somewhere else (e.g.
your llama.cpp working directory) so `llama-server --models-preset` finds it.

The Pushover keys for push notifications are saved in `llama-models.json` (under `Push`), so don't share
that file as it is.

## OpenCode agent tools (MCP servers + LSP)

The **Agent tools** list on the left of the main window sets OpenCode up for C#/.NET work.
Selections are written to `opencode.json` on **Load** (in the same confirmed write as
the model switch; the confirmation lists exactly what will be enabled) or immediately with
**Apply tools to opencode.json now**. *Skip all permission prompts* (YOLO-DANGEROUS) is in
**⚙ Setup** under OpenCode. Restart OpenCode afterwards; it only reads config at startup.

- **LSP.** OpenCode disables every LSP server when its config has no `lsp` key. Checking
  *Enable LSP* writes `"lsp": {}`, which turns the built-in servers on, including C#
  (needs a .NET SDK where OpenCode runs). The model then sees compiler diagnostics after
  each edit. A `csharp` `disabled` override is cleared; other overrides are kept.
- **MCP servers.** Ten curated servers: Roslyn, Microsoft Learn, Context7, NuGet, Grep
  GitHub, GitHub, Sequential thinking, Playwright, Azure, and Memory. Hover one for what it
  needs. Checked servers are added or enabled; unchecked ones are disabled, never deleted.
  An entry you already configured, even under another key, is recognized by its command or
  URL and only has its enabled flag changed, so your own settings (paths, timeouts) survive.
  Both the flat `mcp.<name>` layout and the newer `mcp.servers.<name>` layout are handled,
  and only keys valid for that layout are written.

- **YOLO-DANGEROUS.** Off by default. When checked (after a confirmation prompt), Launch and
  Apply write a `permission` block that sets every OpenCode tool to `allow` (`*`, `read`,
  `edit`, `glob`, `grep`, `bash`, `task`, `todowrite`, `skill`, `lsp`, `question`,
  `webfetch`, `websearch`, `external_directory`, `doom_loop`), so the agent never stops to
  ask. Unchecking removes the block, but only if it is still exactly the YOLO block; a
  permission policy you wrote yourself is left alone. Use it in a throwaway folder or with
  your work committed, since nothing stops a confused model from running a destructive
  command.

Commands run wherever OpenCode runs (for example inside WSL), so install requirements
there: Node.js for the `npx` servers, and the .NET 10 SDK for NuGet (`dnx`). Every MCP
server adds tool definitions to the prompt, which costs context and can confuse smaller
local models. Start with the defaults (Roslyn, Microsoft Learn, Context7), and keep the set
identical across runs when comparing models.

## Claude Code (local model)

The **Claude Code settings.json** row in **⚙ Setup** points a local
[Claude Code](https://code.claude.com) install at the model you load. It works alongside
OpenCode: either agent, or both, can be synced. llama-server speaks the Anthropic Messages
API itself, so no proxy is needed.

1. Click **Default** to use `%USERPROFILE%\.claude\settings.json` (Claude Code's user
   settings), or **Browse…** to pick another file. If Claude Code runs in WSL, pick
   `\\wsl.localhost\Ubuntu\home\<you>\.claude\settings.json` instead. Blank turns the sync
   off.
2. Keep **Sync on load** checked. Loading a profile then writes Claude Code's `env` block
   (shown in the same confirmation as OpenCode). **Apply** does the same for the running
   profile, or the selected one, without relaunching the server.
3. Start `claude` as usual, or begin a new session. Claude Code reads these settings at
   startup.

What gets written, all inside `env` (every other setting in the file is kept):

| Variable | Value |
|---|---|
| `ANTHROPIC_BASE_URL` | `http://<host>:<port>` of the profile (`0.0.0.0` becomes `127.0.0.1`) |
| `ANTHROPIC_AUTH_TOKEN` | `local` (llama-server ignores it unless started with `--api-key`) |
| `ANTHROPIC_MODEL`, `ANTHROPIC_DEFAULT_OPUS_MODEL` / `_SONNET_` / `_HAIKU_` | the profile's **Alias**, so subagents and background calls stay local too |
| `CLAUDE_CODE_MAX_CONTEXT_TOKENS` | the profile's context size, so compaction and the status line use the real window instead of the 200K Claude Code assumes for unknown models |
| `CLAUDE_CODE_AUTO_COMPACT_WINDOW` | the context size, when it is 100K or more (Claude Code's minimum; for smaller windows it is removed) |
| `CLAUDE_CODE_MAX_OUTPUT_TOKENS` | context / 4, between 4,096 and 32,768 (same rule as OpenCode's `limit.output`) |

- **Restore Anthropic** removes exactly those variables (and LlamaLauncher's YOLO mode), so
  Claude Code goes back to Anthropic's servers and your normal login. The first time an
  existing file is changed, it is copied to `settings.json.llamalauncher.bak`.
- **YOLO-DANGEROUS** (Claude Code row, off by default, asks for confirmation) sets
  `permissions.defaultMode` to `bypassPermissions` and `skipDangerousModePermissionPrompt`,
  so every tool runs without asking. Unchecking puts back the mode that was there before
  (or removes both keys), but only while the mode is still `bypassPermissions`; a mode you
  chose yourself is left alone, and so is a `bypassPermissions` mode that was already in
  the file before LlamaLauncher first changed it.
- A load that would leave `settings.json` (or `opencode.json`) exactly as it is doesn't
  rewrite it, so its comments and the `.llamalauncher.prev` backup are kept.
- Don't give a profile an alias that starts with `claude-`. Claude Code ignores the
  context override for those ids, and the log warns about it.
- Loading a model does not copy MCP servers or LSP to Claude Code. To add the servers ticked
  under **Agent tools**, press **Apply tools to Claude Code now** (see
  [MCP servers in Claude Code](#mcp-servers-in-claude-code)).

## MCP servers in Claude Code

**Agent tools → Apply tools to Claude Code now** adds the ticked MCP servers to Claude Code as
**user-scope** servers, available in every project. It works whether or not Claude Code uses a
local model, and it doesn't touch `settings.json`. It uses Claude Code's own commands
(`claude mcp add-json` / `claude mcp remove`). Claude Code's `.claude.json` (in `CLAUDE_CONFIG_DIR`
when that is set) is only read, to see what is there already.

- A ticked server that is missing is added. A server that is already there, under its own name
  or under another name (found by its package or URL, as for OpenCode), is left as it is.
- Claude Code has no "disabled" switch for user-scope servers, so an unticked server is
  **removed**, but only when its entry is exactly what the button added. An entry you changed
  is never removed.
- The GitHub server is not handled here, because it carries your token. Add it with
  **Setup → Add GitHub authentication** (tick Claude Code).
- The button needs the native Claude Code CLI (`claude.exe` on Windows). Start a new Claude Code
  session afterwards.

## Kilo (local model)

The **Kilo** card in **⚙ Setup** does for the [Kilo CLI](https://kilo.ai) what the OpenCode and
Claude Code rows do: loading a profile writes a `llama-local` provider and the model (context
window, output limit, tool calling, optional image input) into `kilo.json`, and the MCP servers
ticked under **Agent tools** are added or enabled. Setup also has *skip all permission prompts*
(YOLO-DANGEROUS) and a per-tool *allow / ask / deny* list.

Before writing, the config is checked by `kilo config check`; if Kilo rejects it, nothing is
written. The first change to an existing file keeps a `.llamalauncher.bak` copy. Tested against
Kilo CLI **7.8.40**. See [KILO_INTEGRATION.md](KILO_INTEGRATION.md) for what is verified, the
config layouts, limitations and troubleshooting.

Keep the Kilo config in a folder of its own, and don't start Kilo in that folder (or any folder
inside it). Kilo also reads a `kilo.json` in the folder it starts in, and in every folder above
it, as a *project* config. Project configs may not use `{env:...}` in MCP headers, so Kilo then
skips the GitHub server and shows *"Config Warning: Skipped MCP "github": variable references
are not allowed in project MCP headers"*.

**MCP servers started with `npx` show as failed ("Connection closed")?** Check your Windows PATH
for an entry with a stray double quote, such as `C:\Program Files\dotnet"`. `cmd.exe` then can't
find `node` or `npx`, although `where npx` still can. LlamaLauncher names such entries in the
OpenCode, Kilo and Claude Code results.

## GitHub authentication

**⚙ Setup → Add GitHub authentication** connects Kilo, OpenCode and/or Claude Code to GitHub's official MCP
server: create a token on GitHub (the card says which kind and opens the page), paste it, tick the tools, and
press **Add / update**. The token is kept in your user environment variable
`GITHUB_PERSONAL_ACCESS_TOKEN`; the tools' configs only reference it. **Read-only GitHub access** (on by
default) lets the agents read issues, pull requests and code without being able to change anything.
See [GITHUB_AUTH.md](GITHUB_AUTH.md).

## Push notifications (Pushover)

**⚙ Setup → Push notifications** sends important events to your phone through a
[Pushover](https://pushover.net) account. Turn the switch on, then paste your **user key** (from the Pushover
dashboard) and the **API token** of a Pushover application you create for LlamaLauncher (**Create app** opens
the page). The **Device** field is optional. **Send test** sends a test notification. **Check keys** checks the
keys with Pushover and lists your devices without sending anything.

Pick what to send:

| Event | Where it comes from |
|---|---|
| A coding agent is waiting for your input | Claude Code's `Notification` hook (permission prompts, MCP forms); OpenCode/Kilo `permission.asked`, `question.asked`, `form.created`. Only if it's still open after about 6 s, so answering at the keyboard sends nothing. |
| A coding agent has finished its task | Claude Code's `Stop` hook (skipped while background tasks are pending); OpenCode/Kilo going idle with no session busy, so a sub-agent finishing inside a task doesn't count. The start of the reply can be included. |
| A coding agent stopped with an error | Claude Code's `StopFailure` hook; OpenCode/Kilo `session.error` / `session.execution.failed` (pressing Esc doesn't count). |
| A model has finished loading | LlamaLauncher (off by default). |
| llama-server stopped unexpectedly | LlamaLauncher: a crash or out-of-memory exit, not Stop or a model switch. Sent at high priority. |

**Install in coding agents** connects the agents picked under Coding agents. It shows the files first:
- **Claude Code:** three `"type": "http"` hooks in settings.json. Claude Code posts its hook JSON to
  LlamaLauncher, and if LlamaLauncher isn't running, Claude carries on as normal.
- **OpenCode and Kilo:** a plugin file, `llamalauncher-notify.js`, in the `plugins` folder beside the config
  (or `.opencode/plugins` / `.kilo/plugins` for a project-root config). It's plain JavaScript with no
  dependencies and works with both plugin formats: OpenCode 2.x's `setup()` and the `server()` form used by
  OpenCode 1.x and Kilo. Restart OpenCode or Kilo after installing.

The hooks only tell LlamaLauncher what happened, on `http://127.0.0.1:47321/llamalauncher/<secret>/<agent>`.
LlamaLauncher decides what to send, so the Pushover keys never leave its settings file and changing the ticks
needs no reinstall. Repeats of the same event from the same session within 20 s are sent once. **Remove from
coding agents** takes out only what LlamaLauncher added.

**Agents in WSL:** with WSL's NAT networking, 127.0.0.1 inside WSL is not Windows. Set **Address the agents
use to reach this PC** to the PC's LAN address (the one WSL uses for llama-server), allow the port through
Windows Firewall, and press **Install** again. Setup warns when a picked agent's config is inside WSL.

## Packaging & releases

Building installers (Windows Inno Setup, Linux `.deb`/`.tar.gz`) and the GitHub
Actions release flow are documented in **[PACKAGING.md](PACKAGING.md)**. The
`.exe` file icon is embedded via `<ApplicationIcon>` in the csproj.

## Contributing

See **[CONTRIBUTING.md](CONTRIBUTING.md)**. In short: keep
`LlamaServerLauncher.BuildArguments` and `PresetIniService` in sync when adding
fields, and open focused PRs.

## Fonts

The interface uses [Saira](https://github.com/Omnibus-Type/Saira) and
[IBM Plex Mono](https://github.com/IBM/plex), both under the SIL Open Font License 1.1.
They are embedded in the app; the licences are in `Assets/Fonts` and are copied next to
the app as `licenses/`.

## License

[MIT](LICENSE) © AptusWorks LLC. Update the copyright holder in `LICENSE` and the
metadata in `LlamaLauncher.csproj` if you fork or re-publish.
