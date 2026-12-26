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
Worker session (own provider process, Claude Code or Codex)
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
* Local session IDs are separate from provider session/thread IDs; the provider ID is stored for resume.
* Nothing is inferred: reasoning, usage and file activity are shown only when the provider reports them.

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
* Reader/writer exclusion per canonical directory root: any number of readers, or exactly one writer. Roots are compared after resolving
  symlinks and junctions, across all projects, so two projects that share a directory cannot write concurrently. Review tasks are readers:
  they wait for a running writer and block new writers while they run, so they see a stable tree.
  Parallel writers exist only as an explicit user opt-in and only for tasks with disjoint declared scopes.
* State transitions are persisted (with a transition log) before the corresponding action is dispatched.
* Every attempt is a separate record with its provider session, process identity (PID + start time), error and timing.
* Budgets instead of round limits: tasks per workflow, attempts per task, identical failures (fingerprint), task and idle timeouts,
  consecutive non-progress coordinator turns. Exceeding one stops with a stated reason; the user can continue deliberately.
* Pause stops dispatching and leaves running work alone. Cancel interrupts the provider turn and propagates to dependents.

**Results**: the worker ends with a structured report (summary, changed files, verification, limitations). These are stored as claims. The
backend adds what it observed itself (Git working-tree difference before/after the attempt). Worker output is passed to the coordinator as
length-limited JSON data marked as untrusted.

**Delivery**: one delivery record per task attempt. `Pending → Delivering` when the continuation is handed to the provider, `Delivered` on
the first provider acknowledgement. A crash in between leaves `Delivering`; on restart it becomes `Ambiguous` and is delivered again, marked
`redelivery: true`, so the coordinator neither loses a result nor acts twice unknowingly.

**Recovery** (on startup): tasks that were running become `Interrupted` with a reason; interrupted read-only tasks may be retried, interrupted
write tasks are never rerun automatically (the user chooses: rerun, mark failed, or mark completed after inspecting the tree). Nothing is
reverted automatically. Orphaned provider processes are terminated only if PID **and** start time match the stored identity. Pending approvals
of dead sessions are marked stale and are never replayed.

## Permissions

Per agent: Allow / Ask / Deny for read, write, commands, network, external directories, Git commit, Git push and delegation. Each provider
reports how it enforces each category (`Enforced`, `ApprovalGated`, `Advisory`, `Unsupported`); the settings UI shows this next to the
configured value. If a required restriction cannot be enforced the session is not started (fail closed). The application never passes a
permission-bypass flag.

* Coordinators are read-only by default and are the only sessions with orchestrator tools.
* Chat sessions (coordinator and direct chats) run outside the scheduler's writer lock; for them `Allow` on write and commands is downgraded
  to `Ask`, so every modification is an explicit approval. Scheduled write tasks hold the writer lock and use the agent's policy.
* Approvals are persisted, correlated with the provider's request ID, shown in a dedicated panel, answerable once, and cancellable.

## Persistence

SQLite in WAL mode with foreign keys, versioned migrations, one serialised writer. Tables: projects and directories, agents, teams,
sessions, messages, events (redacted raw diagnostics), workflows, tasks, dependencies, attempts, transitions, results, deliveries, approvals,
user-input requests, usage, notifications, settings. No credentials are stored; secrets found in logged text are redacted.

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
| One process per session, worker sessions closed after each task and resumed by provider ID | bounded resource use; a follow-up keeps the worker's context |
| No Git writes by the application | existing directories are authoritative; no copies, branches, worktrees, commits or reverts |
