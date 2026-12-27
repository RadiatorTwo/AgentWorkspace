# Architecture

Agent Workspace is a native desktop application (C# / .NET 10, Avalonia 12, MVVM) that orchestrates the AI coding agents already installed
and logged in on the machine. The user talks to a coordinator agent; the coordinator delegates through typed tools to worker agents; a
persistent scheduler runs the workers; results come back as structured data and the coordinator is resumed automatically.

There is no web technology in the UI (no WebView, HTML, JavaScript); Markdown and code are rendered with native Avalonia controls.
There is no simulated group chat: delegation is a backend operation on persisted tasks, not text parsed from messages.

## Flow

```
User
 │  message
 ▼
Coordinator session (provider process, e.g. Claude Code)
 │  MCP tool call (loopback HTTP, per-session token → fixed scope)
 ▼
OrchestratorToolHandler ── validates, authorises, deduplicates ──► TaskStore (SQLite)
 ▼
TaskScheduler ── dependencies, concurrency limits, reader/writer locks on canonical roots
 ▼
Worker session (own provider process: Claude Code, Codex or OpenCode)
 │  normalised events, final structured report
 ▼
TaskResult (worker claims + backend observations) ──► Delivery (Pending → Delivering → Delivered)
 ▼
WorkflowEngine ── one continuation message with batched results ──► Coordinator session (next turn)
```

## Projects

| Project | Responsibility | Depends on |
|---|---|---|
| `AgentWorkspace.Core` | domain model, task state machine, permission model, provider contracts and normalised events, store interfaces | – |
| `AgentWorkspace.Infrastructure` | process hosting, line transports, path canonicalisation, secret redaction, executable resolution, read-only Git access, project inspection | Core |
| `AgentWorkspace.Persistence` | SQLite database, migrations, stores | Core |
| `AgentWorkspace.Providers.Claude` | Claude Code adapter (stream-JSON control protocol) | Core, Infrastructure |
| `AgentWorkspace.Providers.Codex` | Codex adapter (app-server JSON-RPC) | Core, Infrastructure |
| `AgentWorkspace.Providers.OpenCode` | OpenCode adapter (Agent Client Protocol), also runs custom OpenAI-compatible endpoints | Core, Infrastructure, Mcp (tool names) |
| `AgentWorkspace.Mcp` | loopback MCP server, tool contracts, schema validation | Core |
| `AgentWorkspace.Orchestration` | scheduler, workflow engine, tool handler, live sessions, prompts, default team, import/export | Core, Infrastructure, Mcp |
| `AgentWorkspace.Desktop` | Avalonia shell: views, view models, Markdown renderer, notification service, settings | all of the above |

Rules that are enforced by the reference graph: Core references nothing else; Orchestration references no provider and no UI; providers do not
know about tasks or workflows; view models call services and contain no scheduling logic and no provider protocol code.

## Providers

`IAgentProvider` exposes status (executable, version, login), models with their supported efforts, a capability matrix, the effective
permission policy and `StartSessionAsync`. `IAgentSession` runs one turn at a time and yields normalised `AgentEvent`s (text deltas,
completed messages, reasoning as reported, tool calls with output, approvals, usage, provider errors, turn completion).

* One provider process per session; standard output and error are drained separately and asynchronously; arguments are passed as a list (no shell).
* Raw protocol lines are kept as redacted diagnostics. Malformed lines become diagnostics and never abort a turn.
* Process exit, idle timeout, authentication failure, rate limits and unavailable executables are classified (`ProviderErrorKind`) and surfaced.
  Rate limit data is also reported as `UsageLimitStatus` events.
* Local session IDs are separate from provider session/thread IDs; the provider ID is stored for resume.
* Nothing is inferred: reasoning, usage and file activity are shown only when the provider reports them.

**Registry** (`ProviderRegistry`): the built-in providers are fixed at startup. Custom endpoints are a second set behind them that is replaced as a whole
whenever saved settings change an endpoint or the OpenCode path, without a restart: readers see either the old or the new list. An ID that belongs to a built-in
provider is dropped from the set. `Changed` is raised on the thread that changed the list, so UI listeners switch to the UI thread. The same step clears the
model cache and wakes the scheduler, because a queued task may now be able to run. Running sessions keep the provider they were started with. An endpoint whose
stored key cannot be used stays in the list and reports why.

Details, capability matrix and verified limitations: [PROVIDERS.md](PROVIDERS.md).

## Orchestration

**Sessions** (`LiveSessionManager`): owns the live provider sessions, persists every normalised event and message, routes approvals and
publishes UI events. A per-session mailbox in `WorkflowEngine` guarantees that a provider session never receives two turns at once; user
messages and backend continuations queue up.

**Tools** (`OrchestratorToolHandler`): see [MCP_TOOLS.md](MCP_TOOLS.md). The caller's project, session and workflow come from the token scope.

**Scheduler** (`TaskScheduler`):

* A task becomes runnable when all dependencies completed. Failed or cancelled dependencies cancel their dependents.
* Limits: global, per provider, per agent, per project. The coordinator's own session does not occupy a worker slot, so a coordinator that
  waits for results cannot starve the worker it is waiting for.
* A provider stands for one inference resource. Each provider can have its own limit (Settings > Providers); without one, OpenCode and
  every custom endpoint run one task at a time, the others the general per-provider limit. All agents on a provider share its limit,
  whatever their identity. Only scheduled tasks count: a chat the user opens with an agent is not held back by it.
* Order of the queue: task priority, then foreground agents before background agents, then the agent's priority, then age.
  Tasks of a background agent take no global or project slot; the provider limit, the agent limit and the writer lock apply to them.
  A running background writer therefore still holds back other writers in the same directory tree.
* A task marked `exclusive` (a benchmark) starts only when nothing runs, nothing starts beside it, and tasks behind it in the queue wait.
  Chats and coordinator turns are not tasks and are not stopped by it.
* A disabled agent gets no session: its queued tasks wait with the reason shown, the tools do not list it and refuse to assign to it.
* Reader/writer exclusion per canonical directory root: any number of readers, or exactly one writer. Roots are compared after resolving
  symlinks and junctions, across all projects, so two projects that share a directory cannot write concurrently. Review tasks are readers:
  they wait for a running writer and block new writers while they run, so they see a stable tree.
  Parallel writers exist only as an explicit user opt-in and only for tasks with disjoint declared scopes.
* State transitions are persisted (with a transition log) before the corresponding action is dispatched.
* Every attempt is a separate record with its provider session, process identity (PID + start time), error and timing.
* Budgets instead of round limits: tasks per workflow, attempts per task, identical failures (fingerprint), task and idle timeouts,
  consecutive non-progress coordinator turns. Exceeding one stops with a stated reason; the user can continue deliberately.
* Pause stops dispatching and leaves running work alone. Cancel interrupts the provider turn and propagates to dependents.
* Retry is never automatic, with one exception: the restart after a usage limit or an unreachable endpoint (below).

**Provider fallback** (worker tasks only): an agent has a primary provider (with model and effort) and an ordered list of fallbacks, each with
its own provider, model and effort (empty = provider default). The list is edited in the agent settings. Coordinator and chat sessions do not
fall back, but their limit events block the provider for worker dispatch.

* `ProviderLimitTracker` remembers until when each provider is blocked. A "reached" status blocks until its reset time; a reset time that is
  unknown, in the past or more than 8 days ahead gives a 15 minute cooldown instead. A limit error without status data blocks for that
  cooldown only if the provider has no unexpired block, so it never overruns a known reset time. A "not reached" status clears the block of
  its own scope (rate limit window or bucket) and the blocks of that provider that were derived from message text or errors. Blocks live in
  memory only and are lost on restart. Expiry is re-checked against the clock at least once a minute and wakes the scheduler.
* **Unreachable block**: a session that cannot start, or a turn that ends, because the provider's endpoint cannot be reached (`ProviderErrorKind.Unreachable`, reported
  only by the OpenCode adapter) blocks the provider for 5 minutes, unless it is blocked already. The next completed turn on it clears this block; usage limits stay. Everything below
  applies to it as to a usage limit: the task moves to the next usable entry or waits, and the restart counts towards the same maximum. The block, the cut-off
  attempt, the notification and the worker prompt say "unreachable" instead of "usage limit".
* Entry selection (`FallbackSelector`, on every dispatch): the first entry, primary first, whose provider can enforce the agent's permissions
  and is not blocked. The primary is therefore used again as soon as its block expires. A full provider slot (or any other concurrency limit
  or lock) is a wait, never a skip to the next entry. If nothing is usable and at least one entry is only blocked, the task stays queued and
  shows the reset times; if no entry can ever run it, it fails. An agent without fallbacks behaves the same way: it waits for the reset.
* Automatic restart: when a usage limit ends a worker attempt, the attempt is recorded as cut off, its session is closed and the task goes back
  to the queue. The restart always uses a fresh session, on whatever entry is then usable, and its prompt warns about possible partial changes.
  This also applies to write tasks: it is the one exception to "retry is never automatic" and to the recovery decision for interrupted write
  tasks, and it applies only to the usage limit and the unreachable endpoint. A user interrupt, a cancel or the task timeout wins over it. There are at most 5 such restarts
  per task; they do not count against the attempts-per-task budget. The final result also lists the files observed as changed by cut-off attempts.
* Notifications: a new block and each restart raise a warning; the limit error of a worker task raises no separate error notification. Giving
  up after 5 restarts (the task fails), and a timeout after a limit error, raise an error.
* Follow-ups: only tasks created by `send_agent_message` prefer the provider of their session, as long as it is usable, even if it has left the
  agent's chain since, but never if it cannot enforce the agent's permissions. Retrying such a task keeps the preference; other tasks use normal
  selection. An automatic restart after a limit cut also uses normal selection, because it starts a fresh session. A follow-up that does not run in the source task's own session gets the source task's instructions and latest result in its prompt.
  Limitation: a follow-up of a follow-up on a fresh session gets only the context of its direct source, not of the tasks before it.

The task monitor shows when a task runs on a provider other than the agent's primary one and marks cut-off attempts; the provider settings show
until when a provider is blocked.

**Results**: the worker ends with a structured report (summary, changed files, verification, limitations). These are stored as claims. The
backend adds what it observed itself (Git working-tree difference before/after the attempt). Worker output is passed to the coordinator as
length-limited JSON data marked as untrusted.

**Delivery**: one delivery record per task attempt. `Pending → Delivering` when the continuation is handed to the provider, `Delivered` on
the first provider acknowledgement. A crash in between leaves `Delivering`; on restart it becomes `Ambiguous` and is delivered again, marked
`redelivery: true`, so the coordinator neither loses a result nor acts twice unknowingly.

**Recovery** (on startup): tasks that were running become `Interrupted` with a reason; interrupted read-only tasks may be retried, interrupted
write tasks are never rerun automatically (the user chooses: rerun, mark failed, or mark completed after inspecting the tree). The only automatic
rerun of a write task is the restart after a usage limit or an unreachable endpoint above. Nothing is
reverted automatically. Orphaned provider processes are terminated only if PID **and** start time match the stored identity. Pending approvals
of dead sessions are marked stale and are never replayed.

### Built-in templates

One built-in agent may commit and push: the Recomp Assistant (git commit, git push and commands on Allow). All others have both on Deny.
The coordinator's prompt routes commits to it after QA passed or when the user asks.

`DefaultTeams` holds nine agent templates and the team "Static Recompilation Team" under fixed IDs, and a template version. At start,
templates newer than the version stored under `templates.seeded_version` are written; an installation without that value that has the
first six agents counts as version 1. An existing record is never overwritten, a deleted one is not created again, and a template is
skipped while another agent has its name. New agents are added to the built-in team if it still exists. Only the two resets write defaults: "Reset selected" writes one built-in agent back; "Reset all agents" deletes every agent and team, the user's own and project overrides included, creates the nine agents and the team again and puts every project on that team. Templates are written whether or not their provider is installed; the agent
panel and the editor mark a provider that is not available.

The rules for every agent are one stored text (`agents.shared_prompt`, editable under Settings > Teams), not part of any agent. A
session's role prompt is: shared rules, the agent's prompt, the protocol with the git rule from the agent's permissions, the project's
instructions.

What is enforced by the application and what is only said in a prompt:

| Rule | Enforced by |
|---|---|
| Only the coordinator delegates | tool scope of the session and `Delegation` permission |
| Write, commands, network, commit, push | the provider's sandbox and approval mechanism, as far as the adapter reports it as enforced (Settings > Agents shows it per row) |
| One task at a time on a local inference server | scheduler (provider limit) |
| Dependencies, one writer per directory tree, timeouts, cancellation | scheduler |
| No second task with the same assignment | fingerprint and idempotency key |
| Review by another agent before completion | `complete_workflow`, when the setting is on (default) |
| Exclusive benchmark task | scheduler, among tasks |
| File scope of a task | prompt only; it also decides whether two writers may run in parallel when that option is on |
| No branches, worktrees, project copies; routing table; "do not duplicate local work" | prompt only |

## Permissions

Per agent: Allow / Ask / Deny for read, write, commands, network, external directories, Git commit, Git push and delegation. Each provider
reports how it enforces each category (`Enforced`, `ApprovalGated`, `Advisory`, `Unsupported`); the settings UI shows this next to the
configured value. If a required restriction cannot be enforced the session is not started (fail closed). The application never passes a
permission-bypass flag.

* Coordinators are read-only by default and are the only sessions with orchestrator tools.
* Chat sessions (coordinator and direct chats) run outside the scheduler's writer lock and use the agent's policy unchanged, like scheduled
  write tasks, which hold the writer lock. A chat with `Allow` on write or commands can therefore modify files while a scheduled task writes.
* The role prompt states the git rule from the agent's policy (`Prompts.GitRule`): commit and push are each capped by the command level.
* Approvals are persisted, correlated with the provider's request ID, shown in a dedicated panel, answerable once, and cancellable.

## Persistence

SQLite in WAL mode with foreign keys, versioned migrations, one serialised writer. Tables: projects and directories, agents, teams,
sessions, messages, events (redacted raw diagnostics), workflows, tasks, dependencies, attempts, transitions, results, deliveries, approvals,
user-input requests, usage, notifications, settings. The only credentials stored are the API keys of custom endpoints, encrypted with Windows DPAPI
for the current user; secrets found in logged text are redacted.

Data directory: `%LOCALAPPDATA%\AgentWorkspace` (Windows) or the platform equivalent; override with `AGENTWORKSPACE_DATA_DIR`.

## Desktop shell

* Left: projects (grouped), sessions, team. Centre: coordinator chat and worker chats in tabs. Right: live activity and task monitor.
  Bottom: output, problems, Git changes (read-only), approvals. Status bar with real counts. Settings window for providers, agents, teams,
  budgets, appearance. Layout sizes, panel visibility and theme are persisted.
* Events from the backend arrive on background threads. They pass through bounded coalescing buffers and are applied to the UI in batches
  (`IUiPump`); streaming text is flushed at most every ~45 ms. Lists are virtualised and have fixed upper bounds
  (chat items, activity entries, output lines, notification entries); older data stays in the database.
* Markdown: Markdig parses, `MarkdownView` builds native controls block by block and, while streaming, rebuilds only the block that changed.
  Code blocks have a lexer-based highlighter and a copy button. Raw HTML is displayed as text.
* Notifications: producers call a thread-safe sink that merges identical notifications under a lock and schedules one UI update. At most three
  toasts, in their own layout row (they never cover content or navigation); a persistent notification centre with counts and dismiss-all;
  a storm of distinct notifications is capped and summarised. Approvals are never toasts.

## Decisions

| Decision | Reason |
|---|---|
| Own minimal MCP server instead of the official SDK | needs per-token scopes and a loopback-only listener inside a desktop process; only two MCP methods are required; verified against the real Claude Code client |
| Codex as worker only | attaching the orchestrator MCP server to Codex was not verified; the adapter refuses rather than pretends |
| Codex user MCP servers disabled in managed threads | verified sandbox bypass through pre-approved MCP tools |
| One process per session, worker sessions closed after each task and resumed by provider ID | bounded resource use; a follow-up keeps the worker's context while the session's provider is usable |
| No Git writes by the application | existing directories are authoritative; no copies, branches, worktrees, commits or reverts |
