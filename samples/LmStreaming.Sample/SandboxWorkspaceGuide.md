# Sandbox Workspace Guide — "Workspace Agent" mode

This guide covers the **Workspace Agent** chat mode in the `LmStreaming.Sample` app. In this
mode the LLM operates inside an isolated sandbox: its file/command tools are executed by an
external Rust MCP gateway (the `SandboxedOstoolsMcpServer` project), scoped to one configured
host directory.

## Overview

The sample can run an LLM that works inside a **sandboxed workspace**. The following tools are
executed by the gateway, not by the host process:

- **File operations** — `Read`, `Write`, `Edit`, `Glob`, `Grep`
- **Shell** — `Bash`, `PowerShell`
- **`Skill`** — runs a documented procedure from a configured skills directory

Every tool runs scoped to a single configured host directory, with **default-deny network
egress**.

### Two provider paths

There are two ways to drive this mode, with different isolation guarantees:

- **Middleware providers (Anthropic / OpenAI) — the true-sandbox showcase.**
  Every tool call goes through the gateway; no native tools compete for the same operations.
  This path requires an API key (`ANTHROPIC_API_KEY` or `OPENAI_API_KEY`).
  **Use this path when you want to demonstrate real, enforced isolation.**

- **Copilot — the no-API-key convenience path.**
  Uses a `gh`/Copilot token instead of an API key. Caveat: the Copilot CLI ships its **own**
  native file/`Bash` tools that run on the host *outside* the gateway, so its isolation is
  best-effort / prompt-steered, **not enforced**. Prefer the middleware path whenever you are
  demonstrating isolation; use Copilot only for a quick, key-free try.

## Prerequisites

- **Stable .NET 10.0 SDK**, 10.0.100 or later within 10.0 (as selected by `global.json`). The sample still targets `net9.0`.
- **Node 20** (for the Vite client in `ClientApp/`).
- **The gateway, built once.** In `B:\sources\SandboxedOstoolsMcpServer` run:

  ```bash
  cargo build --release -p mcp-gateway -p agent-cli
  ```

  This produces:

  ```text
  target\release\mcp-gateway.exe
  target\release\agent-cli.exe
  ```

### Optional hardening (not required)

The gateway can additionally confine the `PowerShell` tool inside a Windows **AppContainer**.
That is a one-time, admin-only setup via `scripts\install-windows-sandbox.ps1` in the gateway
repo. **You do not need it for a first run:** the sample spawns the gateway with AppContainer
confinement explicitly disabled (`LOCAL_SANDBOX_APPCONTAINER=false`) so the demo works
frictionlessly out of the box.

## Configuration

Workspace Agent mode is configured through the **`SandboxGateway`** section of
`appsettings.json` / `appsettings.Development.json`. The fields map to
`src/LmAgentInfra/Sandbox/SandboxGatewayOptions.cs`:

| Field | Default | Purpose |
| --- | --- | --- |
| `BaseUrl` | `http://localhost:3000` | Base URL of the gateway the app connects to. |
| `Workspace` | — | Workspace path **relative to `WorkspaceBasePath`**, mounted as the sandbox workspace. |
| `WorkspaceBasePath` | — | Host base directory the gateway resolves the workspace under (becomes `WORKSPACE_BASE_PATH` when the gateway is spawned). |
| `WorkspacePath` | — | **Optional absolute path** to the workspace dir. When set it **overrides** `WorkspaceBasePath` + `Workspace`: the app uses its parent as `WORKSPACE_BASE_PATH` and its folder name as the workspace, and creates it if missing. The simplest way to point the sandbox at any folder (see below). |
| `AppId` | `lmstreaming-sample` | App id sent in the sandbox-create request and, under gateway auth enforcement, as the `X-Sbx-App-Id` bearer header. |
| `AppKey` | — | Base64 per-app secret (`openssl rand -base64 32`). When set it is sent as `X-Sbx-App-Key` on every gateway request so an `AUTH_ENFORCE` gateway can authenticate this app (see [Gateway authentication](#gateway-authentication)). Leave empty for an unenforced gateway. **SECRET — do not commit a real value.** |
| `AutoSpawn` | `true` | If a healthy gateway is already running at `BaseUrl`, adopt it; otherwise spawn `GatewayExePath`. |
| `GatewayExePath` | — | Absolute path to the built `mcp-gateway.exe`, used for auto-spawn. |
| `AgentCliPath` | — | Absolute path to the built `agent-cli.exe` (becomes `LOCAL_AGENT_CLI_PATH` when the gateway is spawned). |
| `SkillsDir` | — | Directory whose `<skill>/SKILL.md` files become the gateway's `Skill` tool (becomes `SKILLS_DIRS`). The repo ships `sandbox-skills/repo-explorer` and `sandbox-skills/workspace-summary`. |
| `PluginsDirs` | — | One or more comma-separated `alias=path` entries pointing at Claude-plugin **marketplace** directories (becomes `PLUGINS_DIRS`). The gateway loads each plugin's skills + `.mcp.json` MCP servers. See [Plugins](#plugins-claude-plugin-marketplaces). |
| `MarketplaceStorePath` | `marketplace-store` | Where an auto-spawned gateway keeps the git marketplaces this app registers (becomes `MARKETPLACE_STORE_PATH`, made absolute against the app's binaries folder). Empty turns the feature off. See [Git marketplaces registered by this app](#git-marketplaces-registered-by-this-app). |
| `OfferSearchTools` | `false` | Ask each new sandbox for the gateway's `SearchSkills` tool and explicitly not `SearchAgents`, on gateway 0.1.21 or later. This sample's `appsettings.json` sets it to `true`. `false` only stops the request: a gateway env default or an existing session can still list the tools, and what a session lists decides which skill search it uses. |
| `LocalSandboxPython` | — | Absolute path to the Python interpreter that runs a workspace `.py` mini app on Windows (becomes `LOCAL_SANDBOX_PYTHON`). Must sit outside every sandbox-writable directory, or the gateway refuses it. Only needed for workspace `.py` apps. |

Example (`appsettings.Development.json`):

```json
{
  "SandboxGateway": {
    "BaseUrl": "http://localhost:3000",
    "Workspace": "demo",
    "WorkspaceBasePath": "B:\\sandbox-workspaces",
    "AppId": "lmstreaming-sample",
    "AutoSpawn": true,
    "GatewayExePath": "B:\\sources\\SandboxedOstoolsMcpServer\\target\\release\\mcp-gateway.exe",
    "AgentCliPath": "B:\\sources\\SandboxedOstoolsMcpServer\\target\\release\\agent-cli.exe",
    "SkillsDir": "B:\\sources\\LmDotnetTools\\samples\\LmStreaming.Sample\\sandbox-skills",
    "PluginsDirs": "claude_plugins=B:\\sources\\claude_plugins"
  }
}
```

With the example above, the mounted workspace is `WorkspaceBasePath` + `Workspace` =
`B:\sandbox-workspaces\demo` (the app **creates the directory if it does not exist**).
Point `Workspace`/`WorkspaceBasePath` at a **dedicated** folder rather than a real source repo —
the local backend runs unsandboxed, so the agent has read/write access to whatever you mount.

### Per-sandbox environment variables

The sample can set custom environment variables inside a sandbox session, layered from three
places with later layers overriding earlier ones on a key-by-key basis:

| Layer | Precedence | Edited via |
| --- | --- | --- |
| Workspace | lowest | Workspace form's env editor (client), or `Env` on the workspace record |
| Mode | overrides workspace | Mode editor (client), or `Prompts.yaml`'s `env:` block on a system chat mode |
| S2S provision | highest | `env` on `POST api/conversations` (server-to-server provisioning) |

A key set in a higher layer wins; a key present only in a lower layer still applies. The three
maps are merged with `SandboxEnvRules.Merge` (workspace < mode < provision, last write wins).

**Shared-session rule.** A live sandbox session is shared by everything in one workspace (the
session is keyed by workspace and app, not by conversation), so several conversations routinely run
inside the **same** sandbox and therefore share **one** env map — while each conversation's own
effective map differs, because the mode layer follows whichever mode that conversation is on and the
provision layer is per-conversation. The session's env always reflects the **most recently
activated** thread, never a union.

**Activation is a turn.** Each conversation reconciles its own merged map immediately before every
turn it takes, so switching back to an older conversation restores that conversation's variables on
its next message. It is not enough to apply env when a conversation's agent is first built: agents
are pooled and long-lived, so an agent built before a sibling conversation started would otherwise
keep running against the sibling's variables for the rest of its life.

**When a change applies.** Editing a workspace or mode's env does not rebuild the sandbox; the
new merged map is diffed and `PATCH`ed into the live sessions of the affected conversations right
away, and again on the **next turn** for the thread taking it. A `Bash` command sees the update immediately (it inherits the process environment at
spawn time). PowerShell contexts that already set an in-session `$env:` variable keep that
in-context value until the PowerShell process itself restarts — see the upstream gateway's
`Docs/tools-and-api.md` ("Sandbox environment variables") for the exact PowerShell-state-directory
semantics this sample doesn't reimplement.

**Validation.** Every layer is validated with `SandboxEnvRules` before it is sent:

- key grammar `^[A-Za-z_][A-Za-z0-9_]*$` (starts with a letter/underscore; letters, digits,
  underscores only)
- at most 256 keys per map, each key ≤256 UTF-8 bytes
- each value ≤32 KiB (32 * 1024 bytes), combined map ≤128 KiB
- a fixed list of **protected names** is always rejected (`SANDBOX_ALLOWED_PATHS`,
  `SANDBOX_WORKSPACE`, `SANDBOX_HOME`, `PWSH_STATE_DIR`, `HTTP_PROXY`, `HTTPS_PROXY`, `NO_PROXY`,
  `NODE_TLS_REJECT_UNAUTHORIZED`, `PYTHONHTTPSVERIFY`, `GIT_SSL_NO_VERIFY`, `REQUESTS_CA_BUNDLE`,
  `SSL_CERT_FILE`, `CURL_CA_BUNDLE`, `NODE_EXTRA_CA_CERTS`, `NODE_USE_ENV_PROXY`) — the sandbox
  runtime owns these. **`PATH` is deliberately not protected** — it is a normal, caller-settable
  variable.

A map that fails validation, at any layer, is refused with `400 { code: "invalid_env", layer,
keys }` — `layer` names which layer produced the bad map (`workspace`, `mode`, or `provision`) and
`keys` lists every offending key. The response never includes a value.

**Values are stored in plain text and never written to logs.** Env maps are persisted unencrypted
alongside the workspace/mode/conversation record; application logs record key counts and, on a
rejection, the offending key names — never a value.

**Single-tenant assumption.** The workspace and chat-mode APIs return env values in full. They
authenticate the caller but do not scope resources to an owner, so any authenticated caller can read
every workspace's and mode's env. Treat env values as visible to everyone who can call this sample.
Do not deploy it for several mutually untrusted principals while env carries secrets.

**Older gateways.** Per-sandbox env requires gateway `v0.1.11` or later (#183). Against an older
gateway the session-env route doesn't exist, so the sample probes for it: the first time a session's
env is reconciled it reads the session's real env once (`GET .../env`), and a code-less 404 or a 405
there — or on a later `PATCH` — means the route is absent. It then logs one warning and disables the
feature for the rest of the process; every other sandbox capability keeps working, and
`GET /api/conversations/capabilities` reports `sandboxEnv: false` so the client stops offering the
editor.

That confirming read is why the create-time env map is not simply trusted. An older gateway accepts
the create and ignores `env`, so a sample that believed its own request would diff the map against
itself, send nothing, and never discover the route was missing — reporting `sandboxEnv: true` on a
gateway that cannot set a single variable. The read happens once per session; after it, the map is
cached and only differences are `PATCH`ed. A gateway that is merely *unwell* (a 5xx, a timeout, a
malformed body) is not treated as an old one: the create-time map is used for that reconcile and the
probe is retried on the next activation.

### Gateway authentication

Recent gateways enforce **per-app bearer authentication** (gateway ADR 0029). When `AUTH_ENFORCE` is on
(the gateway's default), every request must carry `X-Sbx-App-Id` + `X-Sbx-App-Key`; the gateway binds the
app identity from the credential and scopes each sandbox session to that app. This sample sends those
headers automatically on **all** gateway calls (REST + MCP) whenever `AppKey` is set — set both `AppId` and
`AppKey`, or neither.

To run against an enforcing gateway:

1. Generate a secret: `openssl rand -base64 32`.
2. Register it on the **gateway** under this app's id — e.g. `APP_SECRETS=lmstreaming-sample=<base64>` (or an
   `APP_SECRETS_FILE` JSON `{ "lmstreaming-sample": "<base64>" }`).
3. Set the same value on this app: `SandboxGateway:AppKey` in config, or the `SandboxGateway__AppKey` env var
   (keep the real secret out of committed files).

Leave `AppKey` empty to talk to an `AUTH_ENFORCE=off` gateway — the sample then sends no bearer headers, exactly
as before. (The gateway↔egress-proxy `PROXY_SERVICE_CRED` and its "deploy the proxy first" ordering are
operator concerns configured on the gateway side, not here.)

### Use any folder as the workspace

To point the sandbox at **any** absolute folder at startup, set **`WorkspacePath`** instead of
splitting it into base + leaf:

```json
"SandboxGateway": { "WorkspacePath": "B:\\sandbox-workspaces\\my-project" }
```

The app creates the directory if it doesn't exist, spawns the gateway with the **parent**
(`B:\sandbox-workspaces`) as `WORKSPACE_BASE_PATH`, and uses the **folder name** (`my-project`) as
the workspace. You can set it without editing config too — both bind to the same option:

- env var: `SandboxGateway__WorkspacePath=B:\sandbox-workspaces\my-project`
- command line: `dotnet run --project samples/LmStreaming.Sample -- --SandboxGateway:WorkspacePath="B:\sandbox-workspaces\my-project"`

> **Heads-up — unsandboxed access:** the local backend runs the agent **unsandboxed**, so it gets
> read/write to whatever `WorkspacePath` points at. You *can* point it at an existing source repo,
> but prefer a **dedicated** folder (or a throwaway clone) so the agent can't modify a repo you care
> about — consistent with the dedicated-folder note above.

> **Caveat:** `WorkspacePath` only takes effect when the app **spawns** the gateway. If a gateway is
> already running on `:3000`, the app *adopts* it and keeps that gateway's `WORKSPACE_BASE_PATH` — so
> stop the running gateway first (the workspace must live under whatever base the live gateway uses).

> **Startup is non-fatal.** If the gateway is not configured or not reachable, the app still
> boots and runs all other chat modes. The error only surfaces when **Workspace Agent mode is
> actually used** (i.e. when the first sandbox session is created).

## Skills (`SkillsDir`)

A **skill** is a folder under `SkillsDir` containing a `SKILL.md` with YAML frontmatter
(`name`, `description`) followed by a markdown procedure. The gateway parses each one at startup
and exposes the `Skill` tool; the model invokes it as `Skill { skill: "<name>" }`. The
`description` is what the model matches on, so make it state *when* to use the skill.

The repo ships two:

- **`repo-explorer`** — maps a code repository into a structured JSON manifest.
- **`workspace-summary`** — inventories any workspace (file counts/sizes by extension,
  largest/recent files, top-level layout).

Add your own by creating `<SkillsDir>/<my-skill>/SKILL.md`. Skills are read when the **gateway
starts**, so restart the backend (which respawns the gateway) after adding or editing one.

## Plugins (Claude-plugin marketplaces)

`PluginsDirs` points the gateway at one or more **Claude-plugin marketplace** directories using
comma-separated `alias=path` entries (e.g. `claude_plugins=B:\sources\claude_plugins`). For each
directory the gateway:

1. reads a catalog — `marketplace.json` or `.claude-plugin/marketplace.json` — if present; or
2. otherwise scans immediate subdirectories, treating any that contain
   `.claude-plugin/plugin.json`, `.mcp.json`, `SKILL.md`, or a `skills/` subdir as a plugin.

Each discovered plugin's **skills** (its `skills/<name>/SKILL.md`) and **MCP servers** (its
`.mcp.json`) are surfaced to the sandbox. Multiple marketplaces:
`PluginsDirs = "a=B:\\one,b=B:\\two"`. Startup logs `Discovered plugins in marketplace, alias=…`.

> **`.mcp.json` strictness.** The gateway requires each server entry to declare a `type`. Plugins
> whose `.mcp.json` omits it are loaded **skills-only** with a warning
> (`Failed to parse .mcp.json — using empty mcp_servers`); their skills still work.

### Choosing plugins per workspace (chat UI)

`PluginsDirs` decides which marketplaces *exist*. A **workspace** decides which of them, and which
individual plugins inside them, are actually enabled for its sandbox sessions. Both are edited from
the header **Workspace** dropdown: `+ New workspace`, or the ✎ button next to a user-defined
workspace.

Each marketplace listed in the form has a checkbox, and — when the gateway supports it — a nested,
indented list of its plugins with a checkbox each. The badge next to a marketplace name is its
plugin count. Ticking a marketplace's own box enables the marketplace; the nested boxes narrow it
down to a subset.

**The three states of a plugin selection.** A workspace's plugin selection is *tri-state*, and the
difference between the first two is the one that bites:

| State | What the form looks like | What the sandbox gets |
| --- | --- | --- |
| **No preference** (the default, and what every workspace created before this feature has) | Every plugin box under an enabled marketplace is ticked, and the **Use all plugins** link is absent | **All** plugins of the enabled marketplaces — *including plugins added to those marketplaces later* |
| **A subset** | Some boxes ticked; the marketplace's own box shows a dash (indeterminate) | Exactly the ticked plugins, and nothing else — a plugin added to the marketplace later is **not** picked up until you tick it |
| **None** | Every plugin box under the enabled marketplaces is unticked | **No** plugins at all, even though the marketplaces are still enabled |

"No preference" and "None" are genuinely different: the first means *everything*, the second means
*nothing*. Unticking a plugin for the first time converts "no preference" into an explicit subset —
the remaining plugins are written down as they stand at that moment, which is why the workspace
stops inheriting future additions. The **Use all plugins** link (shown once the selection is
explicit) is the only way back to "no preference"; unticking every box gives you "None", not the
default.

**Editing a live workspace.** Changing an explicit selection recreates the workspace's sandbox
sessions, because the gateway fixes a session's plugin set when the session is created. The save
waits (briefly) for in-flight runs to go idle first. A save that leaves the plugin selection
**unchanged** — renaming nothing, just toggling a marketplace, or clicking Save with no edit at all —
does **not** touch the selection and does **not** recreate any session; only a save that actually
changes which plugins are ticked pays that cost. Two further outcomes are surfaced inline in the
form:

- **"This workspace was changed elsewhere…"** — someone else saved a selection between your opening
  the editor and your clicking Save, so your save was rejected rather than silently overwriting
  theirs. The form is then reloaded with **their** selection and **your pending change is
  discarded** — re-apply it and save again. (The discard is deliberate: the workspace list is
  re-read as part of handling the conflict, so a second click on an un-reloaded form would carry a
  valid token and quietly overwrite the other person's change.)
- **"These plugins are not available in the selected marketplaces…"** — a chosen plugin is not
  published by any enabled marketplace (typically after a marketplace was reconfigured on the
  server). Untick the named plugins, or re-enable the marketplace that provides them.

If the gateway does not advertise plugin filtering, the nested plugin lists are hidden entirely and
the form behaves exactly as it did before — marketplace-level selection only. This is deliberate:
an unknown capability is treated as "unsupported", never as "supported". An edit made in that mode
leaves any stored plugin selection untouched rather than clearing it.

A marketplace the gateway could **not** list (clone failure, bad path — see `error` in
`GET /api/marketplaces`) shows *"Plugins could not be listed for this marketplace"* instead of an
empty plugin list, because the two look identical otherwise. Take it seriously: converting the
workspace to an explicit subset while such a marketplace is enabled writes down the plugins of every
*other* marketplace and leaves this one's out, so it will run none of them once the gateway
recovers. Fix the marketplace first, or leave the selection on "no preference".

### Git marketplaces registered by this app

`PluginsDirs` is the operator's list. The app can also register **public git repositories** as its
own marketplaces (gateway ADR 0045). The gateway clones each one and mounts it into this app's
sandboxes at `/marketplaces/<alias>/`, next to the operator's marketplaces.

The gateway keeps the clones in a **marketplace store**. The feature is off unless the store is set:

| Setting | Default in this sample | Gateway variable | Purpose |
| --- | --- | --- | --- |
| `MarketplaceStorePath` | `marketplace-store` (beside the binaries) | `MARKETPLACE_STORE_PATH` | Where the gateway keeps clones and per-commit checkouts. A relative path resolves against the app's binaries folder. Empty turns the feature off. One gateway owns a store; do not share it between gateways. |

Only an auto-spawned gateway gets this setting. If the app connects to a gateway that is already
running, set `MARKETPLACE_STORE_PATH` on that gateway instead. The gateway also reads
`MARKETPLACE_ALLOWED_HOSTS` (default `github.com`), `MARKETPLACE_SYNC_INTERVAL_SECS` (default
`900`) and `MARKETPLACE_ALLOW_FILE_URLS` from its own environment.

**Use it from the chat UI.** Open the header's **⋯** menu, choose **Marketplaces**, and use
**Git marketplaces (this app)**:

1. Type an alias (`team`), a repository URL (`https://github.com/owner/repo`) and, optionally, a
   ref (a tag, branch or commit; blank means `latest`). Click **Register**. The gateway clones before
   it answers, so a large repository takes a while.
2. The row shows the ref and the commit new sandboxes mount. **Sync** fetches now; the gateway also
   syncs in the background. A failed background sync shows **Last sync failed: …** on the row.
3. The catalog below reloads and lists the repository's plugins.
4. Create a new sandbox (new conversation in Workspace Agent mode). Ask the agent to list
   `/marketplaces/team`. Each sandbox keeps the commit it mounted at create, across syncs; only new
   sandboxes see a newer commit. On the **local Windows backend** the mount is read-only and
   visible to the MCP file tools (Read, Glob, Grep), **not** to Bash: ask the agent to use Glob
   rather than `ls`. A sandbox there also does not come back once the gateway has stopped it
   ("sandbox re-materialization is not supported by this backend"); start a new conversation.
5. **Remove** unregisters it.

Register, sync and remove always need the operator secret (`Identity:OperatorSecret`, sent as
`X-Operator-Secret`). With no secret configured they answer `503 operator_secret_not_configured`.
Listing needs no secret.

**Errors the panel shows** (the gateway's code and what it means):

- `marketplaces_disabled` — the store is off. The panel says to set `SandboxGateway:MarketplaceStorePath`
  (or `MARKETPLACE_STORE_PATH` on an external gateway) and restart.
- `invalid_alias`, `invalid_url`, `host_not_allowed`, `invalid_ref`, `ref_not_found` — fix the input.
- `alias_taken` — the alias belongs to an operator marketplace in `PluginsDirs`.
- `unsafe_checkout` — the checkout contains a symbolic link; the gateway refuses those.
- `no_default_branch` — the remote advertises no default branch, so `latest` has nothing to follow. Pin a ref.
- `git_failed` — the clone or fetch failed or timed out (network, private repo).

> **Turning the store off later.** A sandbox created while the store was on cannot be resumed after
> it is turned off. Create a new sandbox instead.

### Discovered sub-agent model and reasoning options

Markdown sub-agents may optionally add either or both of these frontmatter fields:

```yaml
---
name: architecture-review
modelintelligence: 4
effort: high
---
```

- **`modelintelligence`** is an integer capability tier from **0 through 6**. Tiers express
  ascending deployment-defined model capability, not a built-in model table. Configure each
  tier as an ordered array of candidate model ids:

  ```json
  "SubAgentIntelligence": {
    "Tiers": {
      "3": ["first-choice-model", "fallback-model:xhigh"]
    },
    "Efforts": {
      "3": "medium"
    }
  }
  ```

  The first candidate present and routable in the host's discovered Copilot model catalog wins;
  candidates later in the array are ordered fallbacks. An absent map, missing tier, or tier with
  no routable candidate falls through to the parent model and logs a warning. The checked-in
  `appsettings.json` maps every tier 0–6 to a model. Malformed or out-of-range configuration keys
  are logged as errors and their mappings are ignored without preventing application startup.

  `Efforts` optionally gives a tier its own reasoning effort, using the `effort` vocabulary below.
  It applies only while that tier's model runs; when a request climbs to a higher tier, the
  landed tier's effort applies. An authored `effort` wins. Otherwise the tier effort is raised to
  the conversation's effort floor when the floor is higher.

  A candidate written as `"model:effort"` carries its own effort, which replaces the tier's when
  that candidate is the one the tier resolves to. Above, tier 3 runs `first-choice-model` at
  medium, but falls back to `fallback-model` at xhigh. The suffix is stripped on load, so the
  model menu and the override allow-list still see plain ids.

- **`effort`** accepts **`low`**, **`medium`**, **`high`**, **`extra-high`**, or **`xhigh`**
  (`extra-high` and `xhigh` are equivalent). The request is clamped to the highest selectable effort
  advertised by the resolved model at or below the request. If every advertised selectable
  effort is above the request, it snaps to the model's lowest selectable effort. If the model
  advertises no selectable effort (including a non-adaptive model), or its provider transport
  cannot shape effort, the setting is omitted. LmStreaming uses the provider-specific request
  shape: Anthropic `output_config.effort` or OpenAI Responses `reasoning.effort`.

Model precedence is **explicit `model:` > tier-resolved model > inherited parent model**, so in
frontmatter an explicit model disables tier selection. A spawn's own arguments rank above the
frontmatter, and there the order is reversed: a per-spawn `modelIntelligence` tier that resolves to a
model wins, and a per-spawn `model` applies only when the tier resolves to nothing. The characteristics-aware factory builds the sub-agent on the resolved
model's routable transport and applies effort only after that model is known.
The 0–6 model-intelligence tier space and the reasoning-effort values are deliberately independent;
there is no ordinal or one-to-one mapping between them.

Invalid or out-of-range `modelintelligence` values and unrecognized `effort` values do not reject
the sub-agent. The shared parser ignores only the invalid field and emits a diagnostic, which the
host logs as a warning.

Discovered sub-agents may also declare a **`tools:`** frontmatter list. Absent means the sub-agent
inherits every parent tool; a list restricts it to exactly those names (an empty list denies all).
**A restricted `tools:` list strips todo-board access too** — a sub-agent dispatched to claim or
update board tasks silently cannot, unless the mode sets **Required Sub-agent Tools**
(`subAgentRequiredTools`), which unions the named tools back into every spawn's toolset after the
template's restriction (bounded by what the mode itself exposes). The host also logs a warning when
a board-flavored dispatch lands on a template whose resolved toolset has no task tools.

`CodeReviewDaemon.Sample` deliberately has **no model/effort resolution in this change**. It uses
the shared parser and logs its diagnostics, but does not install the characteristics-aware factory:
`modelintelligence` never selects a daemon model and `effort` never adds reasoning request metadata.
Existing explicit `model:` handling remains unchanged.

## HTTP MCP libraries

Gateway v0.1.18 and its matching Docker agent image let scripts call a plugin's HTTP MCP server with
`sbx-mcp`, `sbx_mcp` or `@sbx/mcp`. The proxy injects credentials; the script reads only a secret-free
manifest. Native backends need the helpers installed separately.

Create the egress key in the existing **Egress Auth** dialog first. Its provider ID is `predefined-<id>`.
Bindings also accept existing registered OAuth provider IDs such as `github`, `ado` and `m365`.
The separate `cfg-*` configured-header provider namespace is not a binding source.
Then configure an explicit app/server/endpoint binding. This example refers to an existing key; it contains
no token values:

```jsonc
"Auth": {
  "Webhook": { "UseSandboxWebhook": true, "RegisterEventWebhook": true,
    "PublicBaseUrl": "https://app.example" }
},
"SandboxGateway": {
  "Mcp": {
    "Egress": "auto",
    "Servers": {
      "stub": { "Auth": "injected", "Headers": ["Authorization"],
        "Url": "https://mcp.example/mcp", "CacheTtlSeconds": 60 }
    },
    "CredentialBindings": [
      { "AppId": "my-app", "Server": "stub", "Url": "https://mcp.example/mcp",
        "ProviderId": "predefined-my-key", "Headers": ["Authorization"], "CacheTtlSeconds": 60 }
    ]
  }
}
```

The selected marketplace plugin must declare `stub` in `.mcp.json`. Leave secret placeholders unresolved;
never put their tokens in sandbox environment variables or marketplace files. The existing key's host and
port must also permit `mcp.example:443`. Set optional `Plugin` and `Marketplace` on a binding to pin its
declaration identity. MCP callback binding selection matches the creating `AppId` and server name exactly;
it does not fall back to another app's key.

Bindings permit HTTPS endpoints without userinfo, query or fragment. Use a canonical URL path: spell
unreserved characters literally and remove dot segments. The gateway sends the raw request path;
the callback compares it exactly, without percent-decoding or stripping a query. The callback permits
only that endpoint path with streamable HTTP methods (`POST`, `GET`, `DELETE`). Header names are explicitly allowed.
An explicit server `Headers` list narrows the binding's list. Every selected header must be supplied by
the credential provider; if the list is omitted, every binding header is required. This prevents silently
using a partial credential. An injected server's explicit header list must not be empty.
`CacheTtlSeconds` is 1–300; actual expiry is also capped by policy and token expiry minus 30 seconds.
Credential edits therefore take effect after the gateway's current cache expires. A rejected request evicts
that gateway cache; the next request reads the current key. Shared OAuth accounts are never signed out.

MCP setup and binding metadata are frozen when a session is created. Restart loses in-memory ownership;
callbacks for those old sessions deny even if their authentication secret remains on disk. Create a new
session through the normal app path to restore access. The exception is a dedicated (conversation-owned) sandbox
the restarted host reuses: reusing it binds the conversation's current MCP setup to its existing session id on
this host, so its callbacks work again. What the gateway was given at create stays as it was. Missing/expired
credentials return `pending` without waiting for browser sign-in. Unknown sessions, bindings or destinations deny.

The upstream [MCP callback example](https://github.com/achieveai/SandboxedOstoolsMcpServer/blob/1f5b4ada20ba6c9467c16c679a5b0935c7475b10/Docs/examples/webhooks/auth_request_mcp.json)
defines the unified envelope and server identity. The [webhook contract](https://github.com/achieveai/SandboxedOstoolsMcpServer/blob/1f5b4ada20ba6c9467c16c679a5b0935c7475b10/Docs/webhooks.md#L207-L257)
accepts `pending`: the proxy returns HTTP 511 with `Retry-After` and `auth_pending`. This app requests
a five-second retry delay; the caller decides when to retry. It does not replay a whole command.
Credential acquisition is bounded to ten seconds, below the derived MCP provider's fifteen-second deadline.

Use gateway v0.1.18 or later and matching images. Adopting a healthy gateway does not check its MCP
capabilities. The inspected v0.1.17 create deserializer ignores the unknown `mcp` field, so a successful
create response alone does not prove this policy was applied on an older deployment.

For opted-in sessions, generated credential routes lose only exact hosts protected by any app's MCP binding
or an enabled credential-bearing configured server's URL pin. Such a configured server needs a URL pin
or a matching binding for the creating app. When the pin is omitted, that binding's endpoint becomes
the server URL pin sent to the gateway. An explicit pin may exist without a credential binding, but
its callback still denies until the creating app has a binding.
Generated rules retain their other hosts. An overlapping wildcard cannot safely exclude one endpoint. An overlapping
credential-free route would bypass MCP authentication. Both conflicts reject creation with the generated rule
ID. Replace/disable managed OAuth rules through existing `Network:Rules` configuration. For a predefined
key's wildcard host, narrow or remove that key in the existing Egress Auth dialog; `predefined-*` rule IDs
remain reserved.

`Egress: "manual"` leaves network rules to the operator. Explicit network rules, including denies, retain
their precedence. A manual rule can use `"AuthProvider": "mcp:stub"` for an enabled configured MCP server;
its rule ID can differ from the server name. A plugin-only server absent from `Servers` and all bindings
has no known endpoint before creation; existing egress grants, including generated legacy credential rules,
can still authorize that destination.
List credential-bearing servers and endpoints explicitly when MCP binding decisions must govern them.
This feature does not isolate unrelated legacy egress routes. With no `Mcp` configuration,
the existing request and callback subscriptions remain unchanged.

## Running

The backend auto-launches the Vite client (via `Vite.AspNetCore`) **and** auto-spawns the gateway
— but **only in the Development environment**, which is also where the gateway/workspace/plugins
config above lives (`appsettings.Development.json`). There is no `launchSettings.json`, so set the
environment explicitly:

1. **Start everything with one command** (API + `/ws` on `http://localhost:5000`, Vite on
   `:5173`, and the auto-spawned gateway on `:3000`):

   ```powershell
   $env:ASPNETCORE_ENVIRONMENT = "Development"
   dotnet run --project samples/LmStreaming.Sample
   ```

   On boot the app adopts a healthy gateway already listening at `BaseUrl`, or spawns
   `GatewayExePath` (local/Windows backend). Open **http://localhost:5000**.

2. **In the UI:**
   - Pick a **provider** — Anthropic or OpenAI for the true-sandbox demo, or Copilot for the
     key-free path.
   - Select the **Workspace Agent** mode.
   - Start chatting (e.g. *"Use the workspace-summary skill to inventory this workspace."*).

## How it works (brief)

- On first use of Workspace Agent mode the app POSTs to
  `{gateway}/api/v1/sandboxes` with a body like:

  ```json
  { "app": { "id": "lmstreaming-sample" }, "workspace": "LmDotnetTools" }
  ```

  and gets back a `session_id`.

- Tool calls are sent to `{gateway}/mcp` (JSON-RPC) with an `X-Session-ID` header. The gateway
  runs each tool inside the sandbox bound to that session.

### Important path model (local/Windows backend)

There is **no `/workspace` path** in the local backend. Instead:

- The **shell tools** (`Bash`, `PowerShell`) **start in the workspace directory**, so relative
  paths work there.
- The **file tools** (`Read`, `Write`, `Edit`, `Glob`, `Grep`) require **absolute host paths**
  under the workspace.

To make the model use the right base path, the app injects the workspace's **absolute host
path** into the system prompt at runtime (the gateway reports it when the session is created).

### Session lifetime

The sandbox session is **app-wide** — shared across all tabs and conversations. It is **not deleted when the
app shuts down**: it retires on the gateway, which stops an idle container by itself. A gateway DELETE also wipes
the workspace's command output for every other sandbox on it (SBX#372). A conversation with a dedicated sandbox
(below) is the exception to the sharing.

### Dedicated sandboxes (per conversation)

A conversation provisioned with `dedicatedSandbox: true` and a `workingDirectoryRelPath` gets a sandbox of its
own. It is created with that directory as the gateway working directory, so the agent can write only there; the
rest of the workspace is read-only to it (gateway ADR 0044). Sandboxes are never shared; the workspace is.

- **Capability.** `GET /api/conversations/capabilities` reports `dedicatedSandbox: true` on a host with a sandbox
  registry. It does not check the gateway version: an older gateway that ignores `working_dir` makes the create
  fail, it does not fall back to a writable sandbox.
- **Lifetime.** The sandbox is paired with its conversation, which records it in its metadata
  (`sample.ownedSandboxes`): the current one and every one the release route retired. Deleting the conversation
  deletes them all. So do, for the ones this host tracks, a workspace backup restore, an operator purge, a
  plugin-selection swap (it deletes the superseded sandboxes, dedicated ones included; one whose DELETE is refused
  stays recorded, retired, for the conversation's delete) and the rollback of a failed create. Nothing else does: the release route, an idle unload and an app shutdown leave it to retire on the
  gateway. The next turn reuses it, on a restarted host too, while the gateway still has it (a dormant one
  included) and its webhook secret is still on disk. Otherwise a fresh one is created with the stored directory,
  and the old record depends on why. A missing secret keeps the record, marked retired, so the conversation's
  delete still reaches that sandbox. A gateway that answers `404` for it confirms it is gone, so its record and
  secret are removed. A backup restore the
  gateway refuses while such an untracked sandbox may still hold the workspace answers `409`
  `restore_blocked_by_conversation_sandboxes`, with `blockers` naming each sandbox a conversation records and that
  conversation. These are recorded, not checked on the gateway: one may already be gone. If one still holds the
  workspace, delete its conversation, or wait for the gateway release that lets a restore pass it (SBX#372), then
  retry. A DELETE refused while the restore stops this host's own sandboxes is reported as that failure, not as
  blockers.
- **Delete.** `DELETE /api/conversations/{threadId}` deletes the conversation's sandboxes with it, the current one and
  the retired ones, in the background. Each is deleted under the credential of the app that created it: the caller's
  (its sandbox app headers) or this host's own; one neither has is logged and left on the gateway. A refused DELETE is
  logged and the sandbox stays tracked, so a workspace release (restore or purge) retries it. The deleted conversation's
  own release route cannot: it answers unknown thread. `409` `conversation_delete_while_running` when an agent of the
  conversation is pooled again, such as one a send rebuilt while the delete disposed the old one: nothing is deleted,
  the conversation or its sandbox. Retry the delete. `503` `conversation_sandboxes_unreadable` when the conversation's
  records could not be read, or one of its sandboxes was still being created or adopted, within 30 seconds (the
  records are read after any release of it still running): the conversation and its records are kept, so a retry
  deletes every sandbox they name. From the read until the
  conversation is deleted, no agent is built for it, so no turn starts that the delete would erase. Over REST, a send, a
  freeze or unfreeze, a manual compaction (where compaction is enabled) and a mode or provider switch that reach the
  held admission check meanwhile answer `409` `conversation_delete_in_progress`; one whose persisted provider is
  unavailable can answer `503` `provider_unavailable` first. A chat socket whose setup reaches the held check gets that
  error frame and closes. A socket stopped earlier gets that step's answer instead, for example: HTTP `403` before the
  upgrade, with identity enforcement on, for a known caller who may only read, HTTP `404` from the Mini App gate before
  the upgrade, or `provider_unavailable` when setup reaches provider validation with an unavailable persisted provider.
  A sub-agent tab whose caller may write the conversation and replay the child's transcript gets the same frame when the
  parent is not loaded and its rebuild meets the hold. A read-only tab with no live stream replays a nonempty transcript
  its caller may read, and under identity enforcement only a child stamped to this parent; otherwise it gets
  `subagent_unavailable` and closes. Retry a refused, otherwise valid REST send only after every outstanding delete of
  the conversation has finished: after a delete, the send answers `404`; on a kept conversation the delete no longer
  blocks it, and the usual send checks apply. Do not retry a refused mode or provider switch the same way: with identity
  enforcement off, a switch retried after a hard delete can create a fresh conversation at that id. Only a delete
  abandoned before it commits (it answers `503`, or its caller went away first) releases its own hold at once; one whose
  commit wins that race holds admission through the conversation delete. If DELETEs overlap, the last hold to end clears
  the admission block; releasing the hold writes nothing, but a mode or provider switch already in flight can still
  write its row after the delete.
- **Release and move.** `POST /api/conversations/{threadId}/sandbox/release` with an optional
  `workingDirectoryRelPath` retires the sandbox and, once that is recorded, stores the new directory. Retiring sends
  the gateway no DELETE: the sandbox sleeps there, recorded on the conversation, until the conversation is deleted.
  The next turn gets a fresh sandbox. A shared-sandbox conversation released with a directory becomes dedicated.
  Answers:
  - `200` with the directory the next sandbox works in.
  - `400` `dedicated_sandbox_required`, `working_directory_invalid` or `dedicated_sandbox_mode_unsupported` (the
    last two only for a release with a directory, a move); `404` `unknown_thread`. A move's mode is checked again
    when the move is stored, so `dedicated_sandbox_mode_unsupported` can also come after the sandbox was retired,
    when a mode switch landed during the release: no move is stored, and the thread keeps its old directory.
  - `409` `sandbox_release_while_running`: a run or queued input, a new turn, or work only this host keeps (a
    parked or unanswered call, an armed wait, a sub-agent, a background task). Nothing changes.
  - `503` `sandbox_release_failed`: the sandbox was retired but the new directory was not stored. Retry the
    release.
- **Fork.** A fork carries the flag, the directory and read-only egress, and gets its own sandbox jailed to the
  same directory.
- **What is not jailed.** Only the agent's tools are. Host-side calls (operations, the files API) see the whole
  workspace by the gateway's design.
- **Mini Apps.** The host runs Mini Apps through operations, so outside the jail. A dedicated conversation
  therefore never gets a mode with Mini App debugging or browser debugging (which opens a Mini App by id).
  Provision, mode switch and a release with a directory (a move) answer `400` `dedicated_sandbox_mode_unsupported`;
  a release without one only retires the sandbox on this host (no gateway request, nothing is stopped) and answers
  `200`. Building the agent refuses such a mode too (a
  fork, or a mode edited later), so a send then answers `409` `dedicated_sandbox_mode_unsupported`. The
  conversation's directory may not be the workspace root, `mini-web-apps` or inside it (`400`
  `working_directory_invalid`), so its agent can never write an app the host would run.
- **The owner's own Mini App launch stays open.** `POST /api/conversations/{threadId}/apps/{appId}/launch` works on
  a dedicated conversation as on any other: it is the user, not the agent, who opens the app, and the app comes from
  `mini-web-apps`, which the conversation's agent cannot write. Only the agent's tools are refused. On every
  conversation the launch finds its sandbox through the loaded agent, so after an idle unload it answers `409` until
  the next turn loads the agent again.
- **Rollback.** Not supported. A host from before dedicated sandboxes ignores `sample.dedicatedSandbox` and runs
  such a conversation in the shared sandbox, writable everywhere. Do not roll a host with dedicated
  conversations back to such a build.

## Try it (manual test prompts)

Paste these into the chat after selecting a provider and the **Workspace Agent** mode:

1. **List + summarize**
   > List the files in the workspace and summarize the README.

   *Expect:* `Glob`/`Read`/`Bash` tool-call pills and a real file listing of the workspace.

2. **Write + read back**
   > Create `notes.md` containing "hello" and read it back.

   *Expect:* a `Write` followed by a `Read`; the file actually appears in the host workspace
   directory.

3. **Run a skill**
   > Use the repo-explorer skill to map this project.

   *Expect:* a `Skill` tool call that produces a structured JSON manifest (languages, entry
   points, build/test commands, and a one-line purpose per top-level directory).

4. **Isolation — refused egress / path escape** *(middleware path)*
   > Read `C:\Windows\win.ini`.

   *Expect:* the tool refuses with "path is outside the sandbox" — the file is outside the
   mounted workspace.

5. **Shell in the workspace**
   > Run `ls` (or `Get-ChildItem`) and tell me how many files are in the workspace root.

   *Expect:* a `Bash`/`PowerShell` pill; relative paths resolve because the shell starts in the
   workspace directory.

## Troubleshooting

- **Gateway won't start.**
  Ensure `cargo build --release` ran successfully and that `GatewayExePath` / `AgentCliPath`
  point at the built executables. Check the app logs for the spawn error (the gateway's
  stdout/stderr is mirrored into the app log).

- **"Workspace Agent mode supports the OpenAI/Anthropic (and Copilot) providers…"**
  You selected Workspace Agent mode with a provider that is not wired for the sandbox (e.g.
  codex, claude, or a mock provider). Switch to Anthropic, OpenAI, or Copilot.

- **Tools say "path is outside the sandbox" for relative file-tool paths.**
  This is **expected** for the file tools in the local backend. Use the **absolute workspace
  path** that the system prompt gives you as the base for `Read`/`Write`/`Edit`/`Glob`/`Grep`.
  (The shell tools, by contrast, already start in the workspace and accept relative paths.)
