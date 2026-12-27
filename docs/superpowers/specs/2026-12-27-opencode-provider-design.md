# OpenCode provider and custom endpoints — design

Date: 2026-12-27
Status: approved 2026-12-27

## Intent

Agents in Agent Workspace can today only run on Claude Code or Codex. The user runs a Magnitude server on the LAN
(`http://192.168.1.107:10100/inference/v1`, OpenAI-compatible) and wants agents to run on its models, and on any other
OpenAI-compatible endpoint they add later.

An OpenAI-compatible endpoint is only a model. It has no file tools, no shell, no permission prompts and no sessions.
OpenCode supplies those and can talk to any OpenAI-compatible endpoint, so OpenCode becomes the third agent CLI, and
custom endpoints are run through it.

## Goals

- A third provider adapter, OpenCode, with the same contract as Claude Code and Codex (`IAgentProvider`,
  `IAgentSession`).
- Custom endpoints are added, edited and removed in Settings: name, base URL, API key.
- Each custom endpoint appears as its own provider in the agent editor, the fallback chain, the task monitor and the
  provider info, with the models the endpoint reports.
- Permissions keep working: the host answers every OpenCode permission request according to the agent's
  `PermissionPolicy`.
- The API key never appears in process arguments, logs, the generated config file or the event stream.

## Non-goals

- No agent loop of our own over `/v1/chat/completions`.
- No Anthropic-compatible endpoints (`/inference/anthropic`). Only OpenAI-compatible in this round.
- No editing of the user's own OpenCode configuration (`~/.config/opencode`, project `opencode.json`).
- No per-model tuning (context size, prices, compatibility flags). What OpenCode discovers is what is used.
- No installer for OpenCode. The user installs it; Settings holds the executable path, as for the other two.

## Anti-goals

- A session that starts although its policy cannot be applied. Fail closed, as the other adapters do.
- A custom endpoint whose key is stored or logged in plain text.
- Capabilities claimed as `Supported` that were only read in the documentation. Anything not run against a real
  `opencode` binary is `NotVerified`.

## Constraints

- OpenCode is v2 (`npm install -g @opencode/cli`). Its docs changed substantially from v1; do not rely on v1 knowledge.
- The design was checked against OpenCode 2.6.7 on Windows with a throwaway ACP client and a fake OpenAI endpoint on
  localhost. What was run is listed under "Verified against OpenCode 2.6.7"; anything not listed there comes only from
  https://opencode.ai/docs.
- The Magnitude server rejects requests from other devices without a key ("A Magnitude API key is required from other
  devices"), so the key field is required for the first real endpoint.
- `SettingsService` states "No credentials are ever stored". This feature breaks that rule on purpose for custom
  endpoint keys; see "Key storage".
- Work starts from branch `provider-fallback` (PR #1, not merged), because the fallback chain and the limit tracker
  are needed here.

## Approaches

How Agent Workspace talks to OpenCode:

| | Approach | Trade-off |
|---|---|---|
| A | `opencode acp`: Agent Client Protocol, newline-delimited JSON-RPC over stdio | Same shape as the Codex adapter. Documented: permission requests, cancel, load/resume, additional directories, HTTP MCP servers with headers, usage. **Picked.** |
| B | `opencode run` per turn | Least code. No permission requests to the host and no clean interrupt, so the permission model cannot be applied. |
| C | OpenCode HTTP API | Over 200 operations, marked experimental, plus port and process management. No gain over A. |

Where custom endpoints are managed:

| | Approach | Trade-off |
|---|---|---|
| 1 | In Agent Workspace Settings; passed to OpenCode at process start | What the user asked for. Needs key storage and a generated config. **Picked.** |
| 2 | Only in the user's own `opencode.jsonc` | No UI and no key storage, but the user edits JSON by hand and every endpoint shows up under one provider. |

The user picked A with 1.

## Design

### Providers the user sees

- **OpenCode** (`opencode`): the built-in entry. Runs OpenCode with the user's own OpenCode configuration and login.
  Lists every model OpenCode reports except those of Agent Workspace custom endpoints.
- **One provider per custom endpoint** (`custom_<slug>`): display name is the endpoint name. Lists only that
  endpoint's models. Runs through the same adapter class.

Separate providers per endpoint are the builder's-side call of this document, not something the user stated. Reason:
the fallback chain, the usage limit tracker and per-provider concurrency are all keyed on the provider ID, so one
endpoint being down or limited must not block the others.

### Custom endpoint record

```
CustomEndpoint { Id, Name, BaseUrl, ProtectedApiKey, Models, Enabled }
```

- `Models` is an optional list of model IDs typed by the user. Empty means discovery only. When set, the IDs are
  written to the provider's `models` in the generated config in addition to `discovery`, so an endpoint without a
  usable model list still works. This is the document's call.

- `Id` is `custom_` plus a slug of the name, fixed at creation. Renaming changes only `Name`.
- `BaseUrl` is the OpenAI base URL including `/v1`. A URL without scheme or not `http`/`https` is rejected in the editor.
- Stored in `AppSettings` as a list. Removing an endpoint that agents or fallback chains still reference is allowed;
  those agents then show the existing "provider not found" state. The editor warns before removal and names the agents.

### Key storage

- The key is encrypted with Windows DPAPI (`ProtectedData`, current user scope) and stored as base64 in the settings
  row. It is decrypted only when a process is started.
- On a non-Windows OS, saving a key is refused with a visible message. The app is developed and run on Windows.
- The Settings UI never shows a stored key. The field shows "stored" and accepts a replacement.
- Every decrypted key is registered with `SecretRedactor` before the process starts.

Known limit, accepted and documented in `docs/PROVIDERS.md` (the document's call): the key is in the environment of
`opencode acp`, so a shell command the agent is allowed to run can read it, and redaction only catches the literal
string. An agent with Commands and Network allowed can therefore leak the key. A local proxy that holds the key would
close this and is out of scope.

DPAPI is this document's call. The alternative, leaving keys to `opencode auth`, would move part of the setup back to
a terminal and out of the Settings screen the user asked for.

### How the endpoints reach OpenCode

Each session has its own `opencode acp` process, and each process gets its own generated config file,
`<data dir>/opencode/<local session id>.json`, named in the `OPENCODE_CONFIG` environment variable and deleted when the
session is disposed. OpenCode merges that file with the user's global config; the user's files are not touched.
The file contains the session's permission rules (see Permissions) and one `providers` entry per enabled custom
endpoint:

```jsonc
{
  "providers": {
    "custom_magnitude": {
      "name": "Magnitude",
      "env": ["AGENTWORKSPACE_KEY_CUSTOM_MAGNITUDE"],
      "package": "@opencode/ai/providers/openai-compatible",
      "settings": { "baseURL": "http://192.168.1.107:10100/inference/v1" },
      "discovery": { "format": "openai" }
    }
  }
}
```

The key is only in the child process environment under the variable named in `env`. The file holds no secret.
When the endpoint has a manual model list, the IDs are added under `models`.

`XDG_CONFIG_HOME` would isolate the session from the user's global OpenCode config, but it is inherited by every shell
command the agent runs and changes where git and other tools look for their config. It is not used.

### Adapter: `AgentWorkspace.Providers.OpenCode`

New project next to the Claude and Codex adapters, same file split: `OpenCodeProvider`, `OpenCodeSession`,
`AcpRpc` (JSON-RPC client; reuse or generalise `CodexRpc` if the framing is identical), `OpenCodeEventMapper`,
`OpenCodePolicy`.

| Contract | ACP |
|---|---|
| `GetStatusAsync` | `opencode --version`, then `initialize`. For a custom endpoint also: models reported for it, else the error. |
| `ListModelsAsync` | `session/new` in the user profile directory, read the `model` config option, filter by provider prefix. Efforts from the `effort` option when present. |
| `StartSessionAsync` | `initialize`, then `session/new` or `session/load`/`session/resume` with `cwd`, `additionalDirectories`, `mcpServers`. Then `session/set_config_option` for `model` (`<provider>/<model>`) and `effort`. |
| `RunTurnAsync` | `session/prompt`; `session/update` notifications become `AgentEvent`s; the response's `stopReason` and `usage` end the turn. |
| `InterruptAsync` | `session/cancel`. |
| `RespondToApprovalAsync` | Answer the pending `session/request_permission` with `once`, `always` or `reject`. |
| Role prompt | Sent on the first turn as a text block with audience `assistant`, which OpenCode passes to the model as separate context. ACP has no system prompt parameter. |
| Orchestrator MCP | Passed in `mcpServers` as an HTTP server with an `Authorization` header. The token is redacted. |
| Resume | `session/resume` (no replay) with the stored OpenCode session ID. |

One `opencode acp` process per session, as with Codex. OpenCode could serve many sessions from one process; that is
left out to keep process ownership and recovery identical to the other adapters.

### Permissions

Out of the box OpenCode's `build` agent runs shell commands and writes files without asking (verified). The generated
config therefore does two things per session:

> Superseded: the build agent now has an allowlist (everything else is denied), and the project's OpenCode configuration is not loaded at all.
> See "OpenCode adapter" in [docs/PROVIDERS.md](../../PROVIDERS.md).

- `agents.build.permissions` is set to one rule, ask for every action and resource. Agent rules are applied last, so
  this wins over an allow-all rule in the project's `opencode.json` (verified). A plain top-level `permissions` rule
  does not (verified: the project rule won).
- For every category the policy denies, a `policies` entry hard-denies the matching tools
  (`{ "action": "tool.use", "resource": "shell:*", "effect": "deny" }`). Verified for shell against a project
  allow-all; the resource names for the other tools follow the Permissions action table and are confirmed per tool
  during implementation.

With that, every action reaches the host as a `session/request_permission` request carrying `toolCall.kind`,
`toolCall.name`, `rawInput` (for shell: `command`, `cwd`) and `locations`. The adapter answers each request from the
agent's `PermissionPolicy`:

| Request kind | Category | Policy `Allow` | `Ask` | `Deny` |
|---|---|---|---|---|
| read, search | Read | answer `once` | raise approval | `reject` |
| edit, delete, move | Write | answer `once` | raise approval | `reject` |
| execute | Commands, or GitCommit / GitPush by the same command patterns as Codex | answer `once` | raise approval | `reject` |
| fetch, web search | Network | answer `once` | raise approval | `reject` |
| outside the session directories | ExternalDirectories | answer `once` | raise approval | `reject` |
| orchestrator MCP tool | Delegation | answer `once` | raise approval | `reject` |
| anything unrecognised | — | `reject` | `reject` | `reject` |

`AllowAlways` from the user answers `always`.

A rejected request ends the turn with `stopReason: "cancelled"` (verified); the model does not get to continue after
a denial. The adapter reports the denial as the reason the turn ended, not as a user interrupt.

Unrecognised tools include the user's own MCP servers from their global OpenCode config, which load into these
sessions. They are rejected, which matches the Codex adapter disabling user MCP servers.

> Superseded: the residual gap named below is closed, because the project's OpenCode configuration is not loaded. What remains is listed in
> "Generated config" and "Permission enforcement (OpenCode)" in [docs/PROVIDERS.md](../../PROVIDERS.md).

`DescribeEffectivePolicy` reports denied categories as `Enforced` (policy entry plus host rejection) and the rest as
`ApprovalGated`. Residual gap, stated in the mechanism text and in `docs/PROVIDERS.md`: a project `opencode.json` that
itself redefines `agents.build.permissions`, adds policies, or loads plugins was not tested and may still weaken this.
That is a repository written to defeat the host, not an ordinary project config.

### Usage limits and fallback

A failed prompt is a JSON-RPC error. Observed shapes:

| Endpoint answer | Error | Maps to |
|---|---|---|
| 429 with `retry-after: 120` | code -32003, `data.errorName: "provider.quota"`, `status: 429`, `retryAfterMs: 120000` | `UsageLimit` with the retry time; the existing fallback chain and limit tracker apply |
| 401 | code -32000, "Authentication required", empty `data` | `AuthenticationRequired` |
| connection refused | code -32603, `data.errorName: "provider.transport"`, after OpenCode's own retries (over a minute in the probe) | see below |

An unknown model maps to `ModelUnavailable`. Everything else is `Other` with OpenCode's message.

**Decided by the user:** `provider.transport` (endpoint unreachable) also moves a task to its fallback. Today only
usage limits do. The endpoint is blocked in the limit tracker for a few minutes (the duration is the builder's call)
and the chain applies; this extends the tracker and the scheduler. The block is shown as "unreachable", not as a usage
limit, in the task monitor and the provider info.

Treating every 429 as a usage limit is this document's call. A short rate limit and an exhausted quota look the same
here; the retry time decides how long the provider is blocked.

### Settings and registry

- `AppSettings` gains `OpenCodePath` (default `opencode`) and `CustomEndpoints`.
- `ProviderRegistry` is built from a fixed list today. It becomes changeable: saving settings rebuilds the custom
  providers, invalidates the model cache and wakes the scheduler, as the path change does today.
- Settings > Providers gains the OpenCode path row and a "Custom endpoints" list:

```
Providers
  Claude Code path   [claude        ]
  Codex path         [codex         ]
  OpenCode path      [opencode      ]

  Custom endpoints (run through OpenCode)                    [+ Add]
  ┌──────────────────────────────────────────────────────────────┐
  │ ☑ Magnitude   http://192.168.1.107:10100/inference/v1        │
  │   API key: stored        [Replace] [Test] [Remove]           │
  └──────────────────────────────────────────────────────────────┘
```

  `Test` runs the status check for that endpoint and shows the model count or the error.

### Capabilities

All `NotVerified` until run against a real binary, then set per result and recorded in `docs/PROVIDERS.md` with the
OpenCode version, as for the other adapters. `OsSandbox` is `Unsupported`: OpenCode has no OS sandbox.

## Verified against OpenCode 2.6.7

Run on Windows on 2026-12-27 with a throwaway ACP client and a fake OpenAI endpoint on localhost. The real Magnitude
server was not used; no key was available.

- `opencode acp`: `initialize`, `session/new`, `session/set_config_option` (model), `session/prompt`, streamed
  `agent_message_chunk`, `tool_call`, `tool_call_update`, `usage_update`, and the prompt result with `usage`.
- `OPENCODE_CONFIG=<file>` adds a config file that is merged with the user's global config. `XDG_CONFIG_HOME` and
  `OPENCODE_CONFIG_DIR` replace the global config instead.
- A custom provider with `env` and `discovery: openai` sends the key as a bearer token to `/v1/models`, and its models
  appear in the `model` config option as `custom_<id>/<model>`. A manual `models` entry also appears.
- Permission behaviour as described under Permissions, including the three precedence cases and the shape of
  `session/request_permission`.
- Error shapes for 429, 401 and connection refused.
- `session/resume` in a new process with a stored session ID keeps the session's model and accepts the next prompt.

Not run, so `NotVerified` until the implementation tests them: `session/cancel` during a turn, HTTP MCP servers with
an `Authorization` header (the orchestrator tools), `additionalDirectories`, the `effort` option on a custom model,
the role prompt as an `assistant`-audience block, policy resource names other than `shell:*`, and everything against
the real Magnitude server.

## Testing

- Unit tests with the existing `FakeTransport` and recorded ACP fixtures in `tests/fixtures`, as for Claude and Codex:
  event mapping, permission classification per policy level, error mapping, model filtering, config generation
  (no key in the file), settings sanitising, key round trip through DPAPI.
- Integration tests against the real binary in `AgentWorkspace.IntegrationTests`, skipped when `opencode` is absent.
- The Settings screen is checked by running the app.

## Left to the builder

- Whether `CodexRpc` is generalised or a second small RPC class is written.
- Naming of internal types and the fixture set.
- Layout details of the endpoint editor within the sketch above.
- Task order after the verification step.
