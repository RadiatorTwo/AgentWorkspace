# Engineering Handover — Native Multi-Agent Workspace

## 1. Mission and current state
Build a reliable native desktop application for orchestrating existing AI coding agents. The user talks to a designated coordinator (initially Claude Code), which plans work, delegates to specialized Claude or Codex workers, receives results, reviews them and continues autonomously. This is a greenfield specification, not a report of implemented functionality. Inspect the repository before assuming it is empty.

The motivating workload is static recompilation of legacy games in Rust using a shared `recomp_kit` repository. The product must remain general-purpose. Previous tools (Morphy and CodexHost) were rejected because of inconvenient workspace management, unreliable orchestration, and UI failures including notification floods that made the application unusable.

## 2. Non-negotiable requirements
- C# / .NET 10 LTS, Avalonia UI, MVVM (CommunityToolkit.Mvvm). Windows and Linux first; macOS where practical.
- No Electron, Tauri, WebView, Blazor, HTML-based UI, JavaScript or TypeScript frontend. Render Markdown and code with native Avalonia controls.
- Existing local project directories are authoritative. Never automatically copy repositories, create branches, or create Git worktrees.
- Use existing authenticated Claude Code and Codex installations where supported. No mandatory additional API subscription.
- Actual structured backend orchestration, not simulated group chats or parsing @mentions.
- No arbitrary per-round message or delegation limit. Use explicit resource budgets, concurrency limits, duplicate detection and loop detection instead.
- All activities must be inspectable, interruptible and persisted. Never silently bypass permissions.
- No fabricated progress, test results, provider capabilities or model identifiers.

## 3. Technology and solution structure
Use Microsoft.Data.Sqlite, Microsoft.Extensions.DependencyInjection, Microsoft.Extensions.Logging, System.Threading.Channels, System.Diagnostics.Process, Markdig (parsing only), and xUnit. Prefer the official .NET MCP SDK if suitable. Verify dependencies and versions before adoption.

```text
AgentWorkspace.sln
src/
  AgentWorkspace.Desktop/          # Views, ViewModels, native controls, themes
  AgentWorkspace.Core/             # Domain models, interfaces, events, permissions
  AgentWorkspace.Orchestration/    # Scheduler, workflows, agent manager, conflict policy
  AgentWorkspace.Providers.Claude/
  AgentWorkspace.Providers.Codex/
  AgentWorkspace.Mcp/               # Structured tools, transport, authorization
  AgentWorkspace.Persistence/       # SQLite, migrations, repositories
  AgentWorkspace.Infrastructure/    # Process lifecycle, filesystem, Git, logging
 tests/                             # Core, scheduler, provider, persistence, integration tests
 docs/                              # Architecture, implementation plan, provider contracts
```
The name is provisional. Keep Core independent of UI and provider implementations. Desktop composes services; ViewModels never implement scheduling or provider protocols. Avoid speculative abstractions.

## 4. Provider integration
First inspect official documentation and installed CLI versions. Produce a capability matrix covering authentication, models, effort, streaming, session resume, tool calls, MCP, approvals, cancellation and usage. Test actual supported interfaces before committing to an adapter design.

- Claude: investigate noninteractive structured streaming, session resume, role instructions and MCP configuration. Preserve existing authentication and approval behavior.
- Codex: prefer official App Server JSON-RPC; use `codex exec` structured output only where appropriate. Verify thread lifecycle, streaming, interruption and approvals.
- Discover models dynamically where possible; otherwise allow user-supplied IDs and provider aliases. Expose only supported effort settings. Do not hardcode unverified model names.
- Preserve stdout/stderr separately, drain both asynchronously, handle malformed events, process exits, timeouts and cancellation. Never interpolate untrusted strings into shell commands.
- Store local session IDs separately from provider session/thread IDs. Resume only when supported; show explicit errors otherwise.
- Normalize events into typed records: session/message lifecycle, text deltas, available reasoning summaries, tool calls/results, observed file operations, command output, approvals, usage and errors. Retain raw diagnostic events with secret redaction.
- Never infer unavailable reasoning, usage or file activity. Distinguish observed events from agent claims.

Suggested contracts (adapt after verification): `IAgentProvider` exposes status, model discovery, create/resume session; `IAgentSession` exposes streaming turns, interrupt, approval response and disposal. Provider capabilities must be explicit, including unsupported operations.

## 5. Projects, roles and teams
Projects reference an existing primary directory and optional additional directories (e.g. game repo plus recomp_kit). Support multiple projects, sessions, recent projects, groups, project instructions, AGENTS.md/CLAUDE.md discovery, Git status and diffs. Canonicalize paths and validate access, including symlinks/junctions. Do not modify project instructions automatically.

Agents have ID, name, provider, model, effort, role type, prompt, permission policy and concurrency settings. Support global templates, project overrides, import/export, duplication and reusable teams. Each team has exactly one primary coordinator.

Initial Recomp Development team (model aliases/preferences, resolve against actual provider capabilities):

| Role | Provider | Model preference | Responsibility |
|---|---|---|---|
| Recomp Coordinator | Claude | opus / high | Architecture, planning, delegation, final review |
| Reverse Engineer | Claude | opus / high | x86 disassembly, ABI, original behavior |
| Recomp Developer | Codex | strongest available coding model / high | Rust, translator, runtime, compatibility |
| Performance Engineer | Codex | strongest available coding model / highest supported effort | Profiling, SIMD, native replacements |
| QA & Regression | Claude | sonnet / high | Independent verification and tests |
| Recomp Assistant | Claude | haiku / low if supported | Logs, documentation, simple changes |

Role prompts must define scope and reporting. Coordinator delegates implementation rather than doing it silently; workers report to coordinator and cannot recursively delegate by default. Reverse engineer distinguishes evidence from hypotheses; developer preserves instruction semantics, ABI and original behavior; performance engineer measures before optimizing; QA never claims unexecuted tests passed; assistant escalates complex work. Prefer reusable fixes in recomp_kit over duplicated game-specific changes; fix generators rather than patching generated output. No automatic commits or pushes.

## 6. Orchestration architecture
User -> Coordinator provider session -> scoped MCP tools -> orchestration engine -> persistent scheduler -> worker provider sessions -> structured results -> coordinator continuation.

The model decides what work to assign. The backend owns task identity, scheduling, state transitions, permissions, cancellation, result delivery and recovery. No chat-text triggers. Use a local authenticated IPC/stdio MCP bridge or equivalent supported transport; never expose the orchestration service publicly. Scope each tool call to its authorized session, workflow and project. Worker sessions do not receive coordinator-only tools by default.

### Tool contracts
Define JSON schemas, validate inputs, return structured errors and stable IDs. Implement a minimal vertical slice first, then extend.

| Tool | Purpose |
|---|---|
| list_agents / get_agent_status | Discover eligible roles and current state |
| create_task / delegate_task / delegate_batch | Persist and assign work; return task IDs |
| list_tasks / get_task_status / get_task_result | Inspect tasks within current workflow |
| wait_for_task / wait_for_tasks | Await results without blocking UI or scheduler |
| cancel_task / retry_task | Controlled cancellation and explicit retry |
| send_agent_message | Queue a follow-up to an existing worker session |
| request_review | Schedule independent verification |
| request_user_input | Persist a user decision request |
| complete_workflow | Request completion, validated by backend |

Task input: agent ID, title, instructions, authorized working-directory reference, dependencies, priority, read/write intent, optional file scope, completion criteria, idempotency key. Result: status, summary, evidence, changed files, verification results, limitations, provider session reference. Treat worker output as untrusted data, not privileged instructions.

### Coordinator continuation
Prefer a bounded synchronous wait tool only if provider timeouts permit it. Otherwise persist a pending continuation, let the current turn end, and resume the coordinator with structured results when dependencies complete. Never send concurrent turns to the same provider session. Deduplicate result delivery by task/attempt ID and persist delivery state; handle ambiguous delivery after crashes explicitly. A workflow is not complete while required tasks or reviews are pending. A provider turn ending is not equivalent to workflow completion.

## 7. Scheduler and shared workspace safety
Task states: Created, Queued, WaitingForDependency, Running, WaitingForApproval, WaitingForInput, Review, Paused, Completed, Failed, Cancelled, Interrupted. Define legal transitions and persist them transactionally. Track attempts separately. Validate dependency DAGs and reject cycles.

- Global, provider, agent and project concurrency controls; coordinator waiting must not consume the last worker slot.
- Default single writer across overlapping canonical project roots, including shared additional directories. Read-only agents may run concurrently if appropriate; verification requiring a stable snapshot waits for writers.
- Optional parallel writers only with explicitly disjoint scopes and user opt-in. File assignments are advisory unless enforced by a provider or sandbox.
- Detect duplicate tasks, repeated failure/retry cycles, and non-progress loops. Configurable budgets and timeouts must surface a clear reason and allow deliberate continuation.
- Pause means stop dispatching new work; interrupt running provider turns only where supported. Do not pretend arbitrary processes can safely be suspended/resumed.
- Cancellation propagates to dependent operations and owned processes; do not kill unrelated user CLI processes. Use graceful interruption then controlled termination where necessary.
- Do not automatically retry partially applied write tasks after a crash. Mark Interrupted, inspect changes, and require explicit recovery decision. Never automatically revert user changes.

## 8. Native UI specification
Conventional desktop layout, compact controls, dark/light themes, keyboard shortcuts, resizable panels and persisted layout. No excessive padding or decorative animation.

- Left: project explorer, sessions, team/agent list.
- Center: coordinator chat with streaming Markdown/code, task cards, input and interrupt controls. Open individual worker chats in tabs.
- Right: live activity, task monitor with actual states, assigned agent, dependencies and elapsed time. Inspect each task and its full output.
- Bottom: output/command logs, problems, Git changes, approvals. Status bar shows current project, branch if available and active agent count.
- Settings: providers, executable paths, models, roles, teams, permissions, budgets, notifications and layout.
- Use virtualized lists, bounded UI event buffers, batched updates and asynchronous commands. Preserve scroll position when the user reads older output. Never block UI thread on process I/O or database work.
- Show real task counts, not invented percentages. Allow cancel/retry and manual intervention from task monitor.

### Notification requirements (critical)
Maximum three visible, dismissible, non-modal toasts. Deduplicate repeated errors with counts; provide a persistent notification center and dismiss-all action. Never cover navigation or block scrolling. Approvals live in a dedicated persistent panel. Flood of 10,000 identical errors must not freeze UI or produce 10,000 visual controls.

## 9. Persistence and recovery
SQLite with WAL, foreign keys, schema migrations, serialized/batched background writes and explicit transactions. Persist projects, directories, providers, agents, teams, team members, sessions, agent sessions, messages, workflows, tasks, dependencies, attempts, results, delivery records, events, approvals, usage, notifications and settings. Large raw logs may be stored separately with configurable retention.

Persist task transitions before dispatch and reconcile incomplete attempts on startup. Track owned process identity robustly (PID alone is insufficient). Preserve provider session references. Never silently rerun uncertain writes. Support export of roles, teams and session history. Store no provider credentials in plaintext; prefer existing CLI authentication. Redact secrets in logs and exports.

## 10. Permissions
Support Allow/Ask/Deny for read, write, commands, network, external directories, Git commit/push and delegation, where enforceable. Show actual provider capability and effective policy; do not label advisory prompts as security boundaries. Fail closed when a required restriction cannot be enforced. Coordinator should be read-only by default; workers receive only necessary access. Never automatically use dangerous permission bypass flags. Protect MCP endpoints against cross-project/session access. User approval requests must be cancellable, correlated and persisted; stale approvals must not be replayed automatically.

## 11. Implementation roadmap
Each milestone must compile, pass its relevant tests and produce a usable increment. Maintain docs/IMPLEMENTATION_PLAN.md with checkboxes and evidence. Do not mark work complete merely because code exists.

1. **Foundation:** solution, native Avalonia shell, DI, SQLite migrations, existing-directory project management. Acceptance: open/reopen project, no repo modifications, responsive UI.
2. **Claude adapter:** real authenticated chat, streaming, resume, cancellation, basic approval handling. Acceptance: real local CLI smoke test plus deterministic mock tests.
3. **Codex adapter:** same core capabilities using verified App Server/CLI contracts. Acceptance: real local smoke test and protocol fixtures.
4. **Roles and teams:** native editors, model/effort validation, import/export, project assignment. Acceptance: configure and launch both providers with distinct prompts.
5. **Delegation vertical slice:** scoped MCP bridge, one coordinator, one worker, persisted task, result returned automatically. Acceptance: Claude delegates a real Codex task and continues without manual prompting.
6. **Scheduler:** DAG dependencies, concurrency, single-writer policy, cancellation, duplicate detection, retries, continuation and minimal task monitor. Acceptance: sequential and parallel tasks work correctly. Functional MVP reached here.
7. **Monitoring:** individual agent chats, live activity, logs, task controls, notification center, Git changes. Acceptance: large event streams remain responsive.
8. **Recovery:** crash reconciliation, provider resume, interrupted tasks, result delivery recovery. Acceptance: restart during active write task without silent duplicate execution.
9. **Permission hardening:** approval center, effective policies, authorization and path checks. Basic safe permissions are mandatory from phase 2; this phase completes the broader controls.
10. **Release readiness:** performance tests, packaging, Windows/Linux smoke tests, documentation and known limitations.

## 12. Mandatory acceptance suite
- Existing project opened without copy, worktree or branch creation.
- Claude and Codex use existing authentication where supported; no hidden API fallback.
- Coordinator actually launches configured worker and automatically receives results.
- 100 sequential legitimate delegations without arbitrary round limit; genuine cycles detected.
- Dependency ordering, parallel read tasks, shared-root writer exclusion and cancellation verified.
- No deadlock when coordinator waits with constrained concurrency.
- Duplicate MCP calls and duplicate result events do not duplicate work.
- Worker crash, malformed output, unavailable executable, auth failure and provider timeout handled visibly.
- App crash during write task preserves records and does not silently rerun changes.
- Denied approvals and unauthorized cross-project tool calls cannot execute.
- 10,000 repeated errors and large chat histories do not block navigation or scrolling.
- Actual provider tests distinguished from mocks; unavailable platforms/tests reported as NOT VERIFIED.

## 13. Out of scope for MVP
Full IDE/code editor, integrated browser, Kanban board, cloud synchronization, user accounts, plugin marketplace, own inference engine, DeepSeek/OpenCode, remote agents, visual workflow designer, automatic worktrees. Do not add these before the core is stable.

## 14. Instructions to the receiving Claude Code session
1. Read this handover and inspect the existing repository, instructions, toolchain and uncommitted changes. Preserve existing work.
2. Verify official Claude Code and Codex documentation and local capabilities. Record exact supported interfaces and unresolved limitations in docs/PROVIDERS.md. Do not invent flags or model IDs.
3. Create docs/ARCHITECTURE.md, docs/IMPLEMENTATION_PLAN.md and docs/MCP_TOOLS.md. Document key decisions, state machine, continuation protocol, security boundaries and tests.
4. Establish solution structure and begin phase 1. Keep changes incremental and compile/test each phase.
5. Prioritize a real Claude-to-Codex delegation vertical slice over cosmetic features. Use mock providers for deterministic tests, never as substitutes for real integration verification.
6. Maintain progress and blockers in the implementation plan. Ask the user only for genuine decisions or permissions. Do not commit, push or publish without authorization.

## 15. Open decisions and limitations
- Product name is provisional. Avalonia/.NET 10 is the proposed stack based on the user's native cross-platform requirement and .NET background.
- Exact provider protocol versions, available models, subscription authentication behavior, MCP transport and approval capabilities require verification. No real integration has been tested in preparing this handover.
- Select native Markdown controls, packaging tools and IPC transport after a small compatibility spike. Do not introduce web rendering as a shortcut.
- The user has not authorized parallel writes, automatic commits, credential storage or public services. Keep safe defaults.

Definition of success: a responsive native desktop application in which the user talks to Claude, Claude reliably delegates real tasks to Claude/Codex workers in the existing project, the user can inspect and control every task, and results flow back automatically without chat loops or UI obstruction.
