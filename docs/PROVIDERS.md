# Providers

Status of the two provider adapters, the interfaces they use and what was verified on the development machine.
Everything in this file was checked against the locally installed CLIs; nothing is taken from memory or assumed.
Where something could not be checked it is marked **NOT VERIFIED**.

Verified on: Windows 11 Pro (10.0.26200), 2026-12-26.

| Tool | Version | Location | Login used |
|---|---|---|---|
| Claude Code | 2.1.358 | `claude.exe` on `PATH` | existing Claude subscription login (`apiKeySource: none`) |
| Codex CLI | 0.179.0 | npm shim `codex.cmd` → `node …/@openai/codex/bin/codex.js` | existing ChatGPT login (`account/read` → `chatgpt`) |
| .NET SDK | 10.0.x (also 9 and 11 installed) | | |

No API key is read, stored or passed by the application. If a CLI is not logged in, the adapter reports
`AuthenticationRequired`; there is no API fallback.

## Capability matrix

`Supported` = exercised by a real integration test (see "Evidence"). `NotVerified` = not exercised; the UI shows it as such.

| Capability | Claude Code | Codex |
|---|---|---|
| Executable + version detection | Supported (`claude --version`) | Supported (`codex --version`, npm shim unwrapped to `node` + script) |
| Authentication status | Supported (`claude auth status`, JSON) | Supported (`account/read`) |
| Model discovery | Supported (`initialize` control request → `models[]`) | Supported (`model/list`) |
| Effort discovery / selection | Supported (`supportedEffortLevels` per model, `--effort`) | Supported (`supportedReasoningEfforts` per model, `turn/start.effort`) |
| Streaming text | Supported (`stream_event` / `content_block_delta`) | Supported (`item/agentMessage/delta`) |
| Multi-turn on one process | Supported | Supported |
| Session resume by provider ID | Supported (`--resume <id>`) | Supported (`thread/resume`; only after at least one turn ran) |
| Tool call events | Supported (`assistant.tool_use`, `user.tool_result`) | Supported (`item/started`/`item/completed`: commandExecution, fileChange, mcpToolCall) |
| Host approvals | Supported (`--permission-prompt-tool stdio` → `can_use_tool`) | Supported (`item/commandExecution/requestApproval`, `item/fileChange/requestApproval`, `item/permissions/requestApproval`) |
| Interrupt a running turn | Supported (`interrupt` control request; session stays usable) | Supported (`turn/interrupt`) |
| Usage reporting | Supported (`result.usage`, `total_cost_usd` as reported) | Supported (`thread/tokenUsage/updated`; no cost reported) |
| Reasoning summaries | Provider sends empty `thinking` blocks in this mode → nothing is shown (never inferred) | Supported when the provider emits `reasoning` items |
| OS-level sandbox | Unsupported (no OS sandbox; enforcement is tool removal + approval gating) | Supported (`sandbox`: `read-only` / `workspace-write`, verified from the `thread/start` response) |
| Orchestrator MCP attachment (coordinator role) | Supported (`--mcp-config` + `--strict-mcp-config`, HTTP, bearer token from env) | **NOT VERIFIED** → the adapter refuses coordinator sessions for Codex with `Unsupported` |

## Claude Code adapter

Interface: the CLI's bidirectional stream-JSON mode. One process per session.

```
claude -p --input-format stream-json --output-format stream-json --verbose --include-partial-messages
       --permission-prompt-tool stdio --setting-sources project,local
       [--session-id <uuid> | --resume <id>] [--model <id>] [--effort <level>]
       [--append-system-prompt <role prompt>] [--disallowedTools <list>] [--add-dir <dir>…]
       [--mcp-config <json> --strict-mcp-config]
```

* Arguments are passed as an argument list (`ProcessStartInfo.ArgumentList`); no shell is involved, role prompts are one argument.
* Messages handled: `system/init`, `stream_event`, `assistant`, `user` (tool results), `rate_limit_event`, `result`, `control_request`, `control_response`.
* Model list: an `initialize` control request without a turn returns `models[]` (`value`, `resolvedModel`, `displayName`, `supportedEffortLevels`). No tokens are spent.
* Approvals: the CLI sends `control_request` / `can_use_tool` (`tool_name`, `input`); the host answers `allow` or `deny`. A denial was verified to prevent the write.
* Interrupt: `control_request` / `interrupt` ends the turn with `result.subtype = error_during_execution`; the process and session remain usable.
* MCP: the orchestrator is attached per session as an HTTP MCP server. The bearer token is referenced as `${AGENTWORKSPACE_MCP_TOKEN}` in the config and
  supplied through the child process environment, so it appears neither in the argument list nor on disk.
* `--setting-sources project,local` by default: user-level hooks and plugins are not loaded into managed sessions (configurable in Settings → Providers).
  Project instruction files (`CLAUDE.md`) are still read by the CLI itself; the application never modifies them.
* The CLI's own delegation tools (`Agent`, `Task`, `Workflow`) are always removed: delegation goes through the orchestrator only.

### Permission enforcement (Claude)

| Category | Deny | Ask | Allow |
|---|---|---|---|
| Read | tools removed | approval per call | allowed |
| Write | `Write`, `Edit`, `MultiEdit`, `NotebookEdit` removed | approval per call | allowed inside project roots |
| Commands | `Bash`, `PowerShell`, … removed | approval per call | allowed |
| Network | `WebFetch`, `WebSearch` removed | approval per call | allowed |
| External directories | calls with paths outside the project roots are denied | approval | allowed |
| Git commit / push | commands matching `git commit` / `git push` are denied | approval | allowed |
| Delegation | orchestrator MCP not attached | — | attached (coordinator only) |

Limitations: with `Ask`, Claude Code itself decides which tool calls raise a permission prompt; allow rules in a project's own
`.claude/settings*.json` can pre-approve calls before the host is asked. `Deny` does not depend on prompts (the tools are removed).
Git commit/push and external-directory checks inspect the tool input (path arguments, command text). A shell command can reach
outside the project or run git indirectly (script, alias) without matching; with `Commands = Allow` these two categories are **advisory**.
With `Commands = Deny` or `Ask` they are enforced or visible to the user. Unknown tools are never auto-allowed (they ask).

## Codex adapter

Interface: `codex app-server` (JSON-RPC 2.0 over stdio, newline-delimited). One process per session.

Sequence: `initialize` → `initialized` → `config/read` → `thread/start` (or `thread/resume`) → `turn/start` … `turn/completed`.

* `thread/start` passes `cwd`, `model`, `sandbox`, `approvalPolicy`, `developerInstructions` (role prompt) and `config` overrides.
* The adapter **always passes a model taken from `model/list`**. Reason: the user's `~/.codex/config.toml` default model was rejected by the
  service for ChatGPT accounts ("not supported when using Codex with a ChatGPT account"); relying on the config default fails.
* The response of `thread/start` is checked: if the reported sandbox is weaker than requested (for example `dangerFullAccess`, or network
  access although denied) the session is **not** started (`PolicyUnenforceable`, fail closed).
* Notifications handled: `turn/started`, `item/started`, `item/completed`, `item/agentMessage/delta`, `item/commandExecution/outputDelta`,
  `thread/tokenUsage/updated`, `error`, `turn/completed`, `serverRequest/resolved`.
* Server requests handled: command / file-change / permission approvals, `mcpServer/elicitation/request` (declined), `item/tool/requestUserInput` (cancelled; user input goes through the orchestrator).

### Security finding: user MCP servers bypass the sandbox

With `sandbox = read-only` and approval policy `on-request`, Codex wrote a file through an MCP server from the user's own Codex configuration
that was configured with pre-approved tools. MCP tools run outside the Codex sandbox. Therefore the adapter reads the configured servers
(`config/read`) and disables every one of them for managed threads (`mcp_servers.<name>.enabled = false` as a `thread/start` config override).
This was verified to be effective. It can be turned off in Settings → Providers (not recommended).

### Permission enforcement (Codex)

| Category | Mechanism |
|---|---|
| Read = Deny | not enforceable → session refused |
| Write Deny | `sandbox = read-only` (OS sandbox) |
| Write Ask / Allow | `sandbox = workspace-write`, writable roots = project directories; Ask → file-change approvals |
| Commands | approval policy `untrusted` (Ask/Deny: every command is an approval request; Deny answers `decline` automatically) or `on-request` |
| Network | `sandbox_workspace_write.network_access`, verified from the `thread/start` response |
| External directories | outside the writable roots the sandbox blocks writes; **reads outside the project are not restricted by Codex** |
| Git commit / push | command text matching on approval requests; advisory when commands are pre-approved |
| Delegation | not available (Codex cannot be coordinator, see above) |

## Known limitations (both providers)

* Codex's built-in `codex_apps` MCP server remains enabled; Codex's native sub-agent feature is not disabled by the adapter.
* Codex read access outside the project directories is not restricted.
* Git commit/push gating is pattern based (see above).
* Windows Job Objects are not used. Orphan cleanup relies on killing the owned process tree and, after a crash, on PID + process start time.
* Provider rate limits are surfaced as provider errors; there is no automatic backoff or retry.
* Linux: the code has no Windows-only paths (executable resolution, process handling and path canonicalisation are platform neutral), but
  nothing was executed on Linux. **NOT VERIFIED.**

## Evidence

Real-provider tests live in `tests/AgentWorkspace.IntegrationTests` and are skipped (reported as "NOT VERIFIED") unless `AW_REAL_PROVIDERS=1` is set,
because they use the logged-in accounts and consume quota.

| Test class | Result (2026-12-26, Windows) |
|---|---|
| `ClaudeRealTests`: status + model discovery; streamed chat + resume; interrupt (session stays usable); Ask policy → approval → denial prevents the write; approved write observed + Deny policy removes the tool | 5 / 5 passed |
| `CodexRealTests`: status + model discovery; streamed chat + resume; interrupt; read-only policy prevents writes even with user MCP servers configured; writer policy allows a workspace write and the file change is observed | 5 / 5 passed |
| `RealDelegationTests` (real Claude coordinator → orchestrator MCP → real Codex worker writes a file → result delivered → `complete_workflow`) | 1 / 1 passed |

Recorded, redacted protocol transcripts from these sessions are used as fixtures for the deterministic adapter tests (`tests/fixtures`).
