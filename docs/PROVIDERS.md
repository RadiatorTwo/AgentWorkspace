# Providers

Status of the three provider adapters, the interfaces they use and what was verified on the development machine.
Everything in this file was checked against the locally installed CLIs; nothing is taken from memory or assumed.
Where something could not be checked it is marked **NOT VERIFIED**.

Verified on: Windows 11 Pro (10.0.26200), 2026-12-26 (Claude Code, Codex) and 2026-12-27 (OpenCode).

| Tool | Version | Location | Login used |
|---|---|---|---|
| Claude Code | 2.1.358 | `claude.exe` on `PATH` | existing Claude subscription login (`apiKeySource: none`) |
| Codex CLI | 0.179.0 | npm shim `codex.cmd` → `node …/@openai/codex/bin/codex.js` | existing ChatGPT login (`account/read` → `chatgpt`) |
| OpenCode | 2.6.7 | npm shim `opencode.cmd` | none; a fake model on localhost |
| .NET SDK | 10.0.x (also 9 and 11 installed) | | |

For Claude Code and Codex no API key is read, stored or passed by the application. If a CLI is not logged in, the adapter reports
`AuthenticationRequired`; there is no API fallback. The only keys the application stores are those of custom endpoints, see
"Custom endpoints" under the OpenCode adapter.

## Capability matrix

`Supported` = exercised by a real integration test (see "Evidence"). `NotVerified` = not exercised; the UI shows it as such.

| Capability | Claude Code | Codex | OpenCode (2.6.7) |
|---|---|---|---|
| Executable + version detection | Supported (`claude --version`) | Supported (`codex --version`, npm shim unwrapped to `node` + script) | The executable is found and started (npm shim `opencode.cmd`). The status check itself (`opencode --version`, then the model list) is **NOT VERIFIED** by a test |
| Authentication status | Supported (`claude auth status`, JSON) | Supported (`account/read`) | **NOT VERIFIED**. A custom endpoint has no login; its status check reports whether the endpoint lists models. For the built-in provider the check does not look at the login |
| Model discovery | Supported (`initialize` control request → `models[]`) | Supported (`model/list`) | Supported (`session/new` → `configOptions`, option `model`) |
| Effort discovery / selection | Supported (`supportedEffortLevels` per model, `--effort`) | Supported (`supportedReasoningEfforts` per model, `turn/start.effort`) | **NOT VERIFIED** (option `effort`). OpenCode offers none for the models of a custom endpoint; the adapter then sends none |
| Streaming text | Supported (`stream_event` / `content_block_delta`) | Supported (`item/agentMessage/delta`) | Supported (`agent_message_chunk`) |
| Multi-turn on one process | Supported | Supported | Supported |
| Session resume by provider ID | Supported (`--resume <id>`) | Supported (`thread/resume`; only after at least one turn ran) | Supported (`session/resume`) |
| Tool call events | Supported (`assistant.tool_use`, `user.tool_result`) | Supported (`item/started`/`item/completed`: commandExecution, fileChange, mcpToolCall) | Supported (`tool_call`, `tool_call_update`) |
| Host approvals | Supported (`--permission-prompt-tool stdio` → `can_use_tool`) | Supported (`item/commandExecution/requestApproval`, `item/fileChange/requestApproval`, `item/permissions/requestApproval`) | Supported (`session/request_permission`); see "Permission enforcement (OpenCode)" |
| Interrupt a running turn | Supported (`interrupt` control request; session stays usable) | Supported (`turn/interrupt`) | Supported (`session/cancel`; session stays usable) |
| Usage reporting | Supported (`result.usage`, `total_cost_usd` as reported) | Supported (`thread/tokenUsage/updated`; no cost reported) | Supported (`usage` in the answer to `session/prompt`; tokens read from the cache are reported apart from the input tokens). The cost comes from `usage_update`; only a cost of 0 was seen, so a priced model is **NOT VERIFIED** |
| Reasoning summaries | Provider sends empty `thinking` blocks in this mode → nothing is shown (never inferred) | Supported when the provider emits `reasoning` items | Supported (`agent_thought_chunk`) |
| OS-level sandbox | Unsupported (no OS sandbox; enforcement is tool removal + approval gating) | Supported (`sandbox`: `read-only` / `workspace-write`, verified from the `thread/start` response) | Unsupported (OpenCode has none) |
| Orchestrator MCP attachment (coordinator role) | Supported (`--mcp-config` + `--strict-mcp-config`, HTTP, bearer token from env) | **NOT VERIFIED** → the adapter refuses coordinator sessions for Codex with `Unsupported` | Supported (`mcpServers` in `session/new`, HTTP, bearer token in a header) |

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

### Usage limit (Claude)

* Data read: the `rate_limit_info` object of `rate_limit_event` (`status`, `rateLimitType`, `resetsAt`, `overageStatus`, `isUsingOverage`).
  Each `rateLimitType` is tracked on its own. Other fields of the event are not used.
* Reached: `status` is `rejected`. Any other status means not reached.
* Extra usage: a `rejected` event is not "reached" while `isUsingOverage` is true and `overageStatus` is `allowed` or `allowed_warning`,
  because requests are still served. **NOT VERIFIED:** nothing was recorded of a provider serving requests on extra usage at 100 %.
* Reset time: `resetsAt` (Unix seconds) of a `rejected` event.
* Errors: while the most recent `rate_limit_event` was `rejected`, an error `result` is classified as a usage limit whatever its text
  says; a successful `result` clears this. Without it, the texts
  "usage limit reached" and "hit your … limit" classify an error as a usage limit. The same texts are looked for in the last lines of
  standard error when the process exits during a turn.
* Verified: `rate_limit_event` with `status: "allowed"` was recorded (`tests/fixtures`).
* **NOT VERIFIED:** `status: "rejected"` and the error texts. No Claude Code usage limit was ever recorded.

## Codex adapter

Interface: `codex app-server` (JSON-RPC 2.0 over stdio, newline-delimited). One process per session.

Sequence: `initialize` → `initialized` → `config/read` → `thread/start` (or `thread/resume`) → `turn/start` … `turn/completed`.

* `thread/start` passes `cwd`, `model`, `sandbox`, `approvalPolicy`, `developerInstructions` (role prompt) and `config` overrides.
* The adapter **always passes a model taken from `model/list`**. Reason: the user's `~/.codex/config.toml` default model was rejected by the
  service for ChatGPT accounts ("not supported when using Codex with a ChatGPT account"); relying on the config default fails.
* The response of `thread/start` is checked: if the reported sandbox is weaker than requested (for example `dangerFullAccess`, or network
  access although denied) the session is **not** started (`PolicyUnenforceable`, fail closed).
* Notifications handled: `turn/started`, `item/started`, `item/completed`, `item/agentMessage/delta`, `item/commandExecution/outputDelta`,
  `thread/tokenUsage/updated`, `account/rateLimits/updated`, `error`, `turn/completed`, `serverRequest/resolved`.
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

### Usage limit (Codex)

* Data read: `account/rateLimits/updated` → `rateLimits` (`limitId`, and `usedPercent` and `resetsAt` of the `primary` and `secondary`
  windows). Each `limitId` is tracked on its own. A bucket whose two windows are both null carries no information and is ignored.
* Reached: a window has `usedPercent` >= 100. `rateLimitReachedType` is ignored; it stays null at the limit.
* Credits: if `credits.hasCredits` or `credits.unlimited` is true, a used-up window does not count, neither as "reached" nor as seen for the
  reset time from the message (below), because requests are still served. **NOT VERIFIED:** nothing was recorded of a provider serving
  requests on credits at 100 %.
* Reset time: the latest `resetsAt` among the exhausted windows.
* Errors: an error is a usage limit if `codexErrorInfo` contains `usageLimit` (any casing) or the message contains "hit your usage limit".
  An RPC error (for example on `thread/start` or `turn/start`) is classified by its message alone; any other one is a protocol error.
  An `error` with `willRetry: true` is never one. The same rules apply to the close message when the process exits during a turn.
* Reset time from the message: only if the session saw no exhausted window, the local time in "try again at h:mm AM/PM" is used, as its
  next occurrence. A time that passed at most 5 minutes ago is treated as unknown, not as tomorrow.

Verified from the application's own event log of two real limit hits (2026-12-26): the window data, the message text, the order of the
notifications (window data before the error), `rateLimitReachedType` staying null at the limit, and the `premium` bucket without windows.

**NOT VERIFIED:**

* The `codexErrorInfo` value of the limit error.
* The message form for the weekly window.
* Whether Codex ever rejects `thread/start` or `turn/start` itself because of the limit, and with this message.

In `tests/fixtures/codex_usage_limit.jsonl` the two `rateLimits` lines are real captures. The `error` and `turn/completed` lines are
constructed around the real message text.

## OpenCode adapter

Interface: `opencode acp` (Agent Client Protocol: JSON-RPC 2.0 over stdio, newline-delimited). One process per session.
What this section says about OpenCode's behaviour was observed with version 2.6.7 and a fake model on localhost; the tests are listed under "Evidence".
Exceptions are marked, and collected under "Not verified (OpenCode)".

The adapter backs two kinds of providers:

* **OpenCode** (`opencode`), the built-in one: runs with the user's own OpenCode configuration and login and lists every model OpenCode
  reports, except those of custom endpoints.
* **One provider per custom endpoint** (`custom_<name>`), see "Custom endpoints".

Sequence: `initialize` → `session/new` (or `session/resume`) → `session/set_config_option` (`mode` if needed, `model`, `effort`) → `session/prompt` … answer
with `stopReason` and `usage`.

* **Minimum version 2.6.7.** `initialize` reports the version. If it is missing, unreadable or older, no session starts (`PolicyUnenforceable`) and the provider
  status shows the reason: an older OpenCode may not know the settings that make it ask. A newer one is accepted, but its number does not show whether these
  settings still work the same way; only 2.6.7 was run.
* `session/new` can answer before OpenCode knows the models of a custom endpoint. The adapter waits up to 10 seconds for them. If there are none, OpenCode gives no
  reason, so the application itself sends one `GET {base URL}/models` with the key (5 seconds at most, no redirects) and fails the start with what it finds: no
  connection or no answer is `Unreachable`, 401 and 403 are `AuthenticationRequired`, anything else is `ModelUnavailable`.
  It never runs a custom endpoint on a model of another provider.
* The role prompt is a text block with audience `assistant` in front of the first prompt. It reaches the model as a separate message.
* Resume uses a new process with the stored session ID; the model gets the earlier exchange.
* The cost of a turn is the difference between two session totals. The first turn after a resume therefore has none.

### Generated config

Each process gets its own config file, named in `OPENCODE_CONFIG`, which OpenCode merges with the user's configuration. The user's files are never
written. The user's own `OPENCODE_CONFIG`, if set, is replaced for managed sessions of the built-in provider, so the file it names is not loaded. The generated file is
deleted with the session; files left by a crash are removed at the next start. It holds the permission rules of the session and, for a custom endpoint, its provider entry.
It holds no secret.

OpenCode goes on without the file when it is missing, and watches it while it runs: with the file gone, before the start or later, it ran a shell command without a
request. A session therefore does not start without the file, and before each turn the adapter checks again and ends the session with `PolicyUnenforceable` if it is
gone. **Not covered:** a file that is deleted during a turn or changed at any time.

**The project's own OpenCode configuration is not loaded.** OpenCode applies it after the generated file, so a project could replace the session's rules. The
adapter therefore sets `OPENCODE_CONFIG_PROJECT_DISABLE=1` and `OPENCODE_DISABLE_PROJECT_CONFIG=1`, which OpenCode reads if the first is not set. Managed sessions lose:

* the project's `AGENTS.md` and `CLAUDE.md`: the model does not get these instructions; put what it must know in the role prompt or the task,
* the project's `opencode.json`: its MCP servers, its provider and model entries, and the files it names under `instructions`,
* the project's `.opencode` directory: commands, agents and skills.

Project plugins and skills in a project's `.claude` or `.agents` directory should be gone too, according to the binary; this was not tested. The user's own
configuration is still loaded.

Order in the 2.6.7 binary, later entries win for agent rules: remote organisation configuration, user configuration, `OPENCODE_CONFIG`, project `opencode.json`
files, project `.opencode` directories, the user's per-project overlay (experimental), `OPENCODE_CONFIG_CONTENT`, system configuration (`ProgramData\opencode`, registry policy).
The switch removes the project's entries and the overlay. An `OPENCODE_CONFIG_CONTENT` in the application's own environment is not passed on to OpenCode; without that, an
allow-all in it ran a shell command without a request. The system configuration still comes after the generated file: whoever can change it on this machine can
change the session's rules. The order is read in the binary; run were only the project's files and `OPENCODE_CONFIG_CONTENT`.

### Permission enforcement (OpenCode)

Out of the box OpenCode writes files and runs commands without asking. Three layers change that:

1. **Allowlist on the `build` agent.** Every action is denied except `read`, `glob`, `grep`, `edit` (also covers `write` and `patch`), `shell`, `webfetch`,
   `websearch`, `skill`, `question`, `todowrite`, `external_directory` and `orchestrator_*`. Each of these asks the host, which answers from the agent's policy.
   The adapter never answers "always"; "always allow" is remembered by the host for the session.
2. **`policies` entries** for what the policy denies. The tool call fails inside OpenCode without a request, and the turn goes on.
3. **The session must stay on the `build` agent**, the only one with these rules. If it starts on another one, or OpenCode reports a switch or an agent that
   cannot be read, the turn fails with `PolicyUnenforceable` and the process is ended.

| Category | Deny | Ask | Allow |
|---|---|---|---|
| Read | `read`, `glob`, `grep` blocked by policy entry | approval per call | host answers yes |
| Write | `edit` blocked by policy entry | approval per call | host answers yes inside the session directories |
| Commands | `shell` blocked by policy entry | approval per call | host answers yes |
| Network | `webfetch`, `websearch` blocked by policy entry | approval per call | host answers yes |
| External directories | host rejects file tools with a path outside the session directories | approval | host answers yes |
| Git commit / push | policy entries `git commit *`, `git push *`, plus the host's pattern on the command | approval | host answers yes |
| Delegation | orchestrator MCP not attached | approval per call | attached, host answers yes |

What this means in use:

* A request the host rejects ends the turn (`stopReason: cancelled`); the model cannot go on after it. A tool blocked by a policy entry does not end the turn.
* **OpenCode slash commands are not available.** A command file can run shell commands and switch the agent without asking, so a prompt that starts
  with `/` is sent with `Message:` in front of it and reaches the model as text.
* **Subagents are not available**, whatever the policy: a child session uses its own agent's rules. Code Mode (`execute`) and OpenCode's tools for managing
  sessions are denied for the same reason, but only by the allowlist: OpenCode checks `tool.use` policy entries only when a tool asks for permission, and
  `execute` does not.
* `opencode_worktree_remove` is still offered to the model, because OpenCode checks it as `edit`. The host rejects the call, which ends the turn.
* Any other tool, among them those of the user's own MCP servers and plugins, is not on the allowlist, and the host rejects unknown names.
* `External directories` does not cover shell commands: a command that touches an outside path arrives as an ordinary shell request.
* A command that both commits and pushes gets the stricter of the two levels.
* Git commit/push checks are pattern based and not a security boundary. OpenCode's own entry misses `git -c … commit`; the host's pattern catches that form.

**A project cannot override the allowlist** in 2.6.7, because its configuration is not loaded. Tested with an allow-all rule for the `build` agent in `opencode.json`,
`.opencode/opencode.json` and `.opencode/agents/build.md`: a shell command still asks the host, and Code Mode is not offered. Without the switch each of the three
ran the command without a request, and a read-only session could run Code Mode scripts. An OpenCode version that does not know the switch would have this gap
again. Versions before 2.6.7 are therefore refused; a later version that drops or renames the switch would not be noticed.

### Custom endpoints

An OpenAI-compatible endpoint (base URL with `/v1`, optional API key) is added in Settings → Providers and becomes a provider of its own in the agent editor
and in fallback lists. OpenCode reads its models from `GET /models`; model IDs can also be typed for an endpoint that lists none.

API keys:

* A key is stored encrypted with Windows DPAPI for the current user. On other systems saving a key is refused.
* The key goes to OpenCode only in the environment of the `opencode acp` process (`AGENTWORKSPACE_KEY_…`), not in arguments and not in the config file.
* The application itself sends the key only to the endpoint, in the `Authorization` header of the one request that finds out why a session got no models.
* **The agent can read it.** Every shell command the agent runs inherits that environment. An agent with Commands and Network allowed can therefore leak the key.
* The key is replaced by `[REDACTED]` in what the adapter reports from a session: messages, tool names, input and output, file paths, approval requests and the reasons
  for automatic answers, usage data, errors and diagnostics. Not replaced: IDs that OpenCode assigns to messages, tool calls and requests; names of changed files that
  the application finds through git; texts a coordinator passes to the orchestrator's tools, such as task instructions.
  This catches only the literal text: a command that encodes the key gets past it.
* A key split across two streamed text chunks is **not** redacted in those chunks. The completed message is.
* Redaction ignores secrets under 8 characters, so shorter keys are refused.

### Errors and usage limit (OpenCode)

| Endpoint | Reported as |
|---|---|
| 401 | `AuthenticationRequired` (403 is treated the same, **NOT VERIFIED**) |
| 404 or an unknown model | `ModelUnavailable` (**NOT VERIFIED**, unit test only) |
| 429 | `UsageLimit`, with the reset time from `retry-after` |
| not reachable during a turn | `Unreachable`, after OpenCode's own retries (more than 80 seconds in the test) |
| not reachable when a session starts | `Unreachable`, after the wait for the models. With typed model IDs OpenCode offers those, so it should show only in the first turn (**NOT VERIFIED**) |
| 401 or 403 for the model list when a session starts | `AuthenticationRequired` (403: unit test only) |

OpenCode waits out a 429 by itself and reports only a retry notice. The adapter cancels the turn at the first notice, so that a fallback can take over; the
session stays usable. If OpenCode does not end the turn within 15 seconds, the adapter ends the turn and the process (unit test only; the real one answered
every time). Every 429 counts as a usage limit, also a short rate limit.

### Not verified (OpenCode)

* The built-in provider with a real login or a real model. It was only run with an isolated OpenCode configuration that contained the fake endpoint.
* How the user's own OpenCode configuration (MCP servers, plugins, agents, rules) interacts with the generated one. The tests use empty OpenCode directories.
* Rejecting a permission request that is open at the moment OpenCode switches the agent (unit test only).
* A real OpenAI-compatible server. All runs used the fake endpoint of the test project, with a key and without typed model IDs.
* Which servers OpenCode itself contacts. It may contact its own at start: it lists its own online models even with empty directories. The tests only show that
  the selected model and the request for the session title stay on the endpoint.
* The status check, the `effort` option, and the cost of a priced model (see the capability matrix).

## Known limitations (all providers)

* Codex's built-in `codex_apps` MCP server remains enabled; Codex's native sub-agent feature is not disabled by the adapter.
* Codex read access outside the project directories is not restricted.
* Git commit/push gating is pattern based (see above).
* Windows Job Objects are not used. Orphan cleanup relies on killing the owned process tree and, after a crash, on PID + process start time.
* A usage limit (see "Usage limit" per adapter) or an unreachable endpoint (OpenCode only) blocks the provider and restarts the worker task it cut off, on a fallback or after the reset,
  at most 5 times per task; a cancel, interrupt or timeout prevents the restart. With no known reset time the wait is the 15-minute
  cooldown, for an unreachable endpoint 5 minutes ([ARCHITECTURE.md](ARCHITECTURE.md)). Other provider rate limits are surfaced as provider errors; there is no automatic backoff or retry for them.
* Linux: the code has no Windows-only paths (executable resolution, process handling and path canonicalisation are platform neutral), but
  nothing was executed on Linux. **NOT VERIFIED.**

## Evidence

Real-provider tests live in `tests/AgentWorkspace.IntegrationTests` and are skipped (reported as "NOT VERIFIED") unless `AW_REAL_PROVIDERS=1` is set,
because the Claude Code and Codex tests use the logged-in accounts and consume quota. `RealOpenCodeTests` follows the same switch but talks only to a fake endpoint in
the test process, and gives OpenCode its own data and configuration directories.

| Test class | Result (2026-12-26, Windows) |
|---|---|
| `ClaudeRealTests`: status + model discovery; streamed chat + resume; interrupt (session stays usable); Ask policy → approval → denial prevents the write; approved write observed + Deny policy removes the tool | 5 / 5 passed |
| `CodexRealTests`: status + model discovery; streamed chat + resume; interrupt; read-only policy prevents writes even with user MCP servers configured; writer policy allows a workspace write and the file change is observed | 5 / 5 passed |
| `RealDelegationTests` (real Claude coordinator → orchestrator MCP → real Codex worker writes a file → result delivered → `complete_workflow`) | 1 / 1 passed |
| `RealOpenCodeTests` (2026-12-27, OpenCode 2.6.7; list below) | 37 / 37 passed |

What the tests in `RealOpenCodeTests` show:

| Subject | Test |
|---|---|
| Streaming, reasoning, usage | `Chat_turn_reports_text_reasoning_and_usage` |
| Models of a custom endpoint; models that arrive late | `Custom_endpoint_lists_exactly_its_own_models`; `Start_waits_for_an_endpoint_that_lists_its_models_late` |
| Built-in provider (isolated configuration, fake model) | `Built_in_provider_uses_the_models_of_the_users_configuration_and_still_asks` |
| Host approvals, writes, file operations | `Write_and_shell_ask_the_host_and_a_rejection_holds`, `Allowed_write_is_observed_and_a_read_only_session_writes_nothing` |
| Policy entries | `Denied_tools_fail_without_a_request_and_the_turn_goes_on`, `Denied_git_commands_fail_without_a_request_although_commands_are_allowed` |
| An inherited `OPENCODE_CONFIG_CONTENT` cannot loosen the rules | `Inherited_configuration_content_does_not_silence_ask` |
| Project configuration cannot loosen the rules | `Project_config_does_not_lift_a_denial`, `Project_config_does_not_silence_ask`, `Project_config_does_not_bring_code_mode_back_in_a_read_only_session` |
| What of the project is not loaded | `Project_configuration_is_not_loaded` |
| Session directories | `Write_is_judged_by_the_session_directories` |
| Code Mode, child sessions, worktree removal | `Model_cannot_start_a_session_that_does_not_ask`, `Worktree_removal_which_opencode_treats_as_an_edit_is_rejected_by_the_host` |
| Slash prompts, role prompt | `Prompt_that_starts_with_a_slash_runs_no_command`, `Role_prompt_reaches_the_model_and_a_slash_prompt_after_it_stays_text` |
| Leaving the `build` agent | `Leaving_the_build_agent_ends_the_session` |
| Interrupt, resume | `Interrupt_ends_a_waiting_turn_and_the_session_stays_usable`, `Resume_in_a_new_process_continues_the_conversation` |
| Orchestrator MCP | `Orchestrator_tool_arrives_under_its_own_name_and_reaches_the_server` |
| Errors | `Refused_key_is_reported_as_missing_authentication`, `Rate_limit_ends_the_turn_as_a_usage_limit`, `Stopped_endpoint_is_reported_as_unreachable`, `Endpoint_that_is_down_at_the_start_is_reported_as_unreachable`, `Refused_key_is_reported_when_the_session_starts` |
| API key | `Key_is_in_no_event_although_a_command_prints_it` |

Recorded, redacted protocol transcripts from these sessions are used as fixtures for the deterministic adapter tests (`tests/fixtures`).
The exception is `codex_usage_limit.jsonl`, which is partly constructed (see "Usage limit (Codex)").
