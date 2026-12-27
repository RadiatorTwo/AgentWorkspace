# Implementation plan and status

Source of requirements: `HANDOVER.md`. This file tracks the roadmap of its section 11, the acceptance criteria of section 12 and the evidence
for each item. Last updated: 2026-12-26.

Legend: `[x]` done and verified by the stated evidence · `[~]` implemented, verification incomplete (stated) · `[ ]` not done.
"Mock" = deterministic test with scripted provider sessions. "Real" = test against the installed, logged-in Claude Code and Codex CLIs.
Anything not covered by a test or a recorded run is listed under **NOT VERIFIED**; it is not claimed to work.

## How to build and test

```
dotnet build AgentWorkspace.sln
tests/AgentWorkspace.Tests/bin/Debug/net10.0/AgentWorkspace.Tests.exe                       # deterministic suite (mock providers, headless UI)
AW_REAL_PROVIDERS=1 tests/AgentWorkspace.IntegrationTests/bin/Debug/net10.0/AgentWorkspace.IntegrationTests.exe   # real CLIs, uses quota
src/AgentWorkspace.Desktop/bin/Debug/net10.0/AgentWorkspace.Desktop.exe                     # the application
```

The test projects use Microsoft.Testing.Platform (xUnit v3); the test executables are run directly. Without `AW_REAL_PROVIDERS=1` the real
tests are skipped with the message "NOT VERIFIED". `AW_SCREENSHOT_DIR` selects where the headless UI tests save rendered frames.

## Latest results (Windows 11, 2026-12-26)

| Suite | Kind | Result |
|---|---|---|
| `AgentWorkspace.Tests` | Mock + headless Avalonia (real controls, Skia rendering, no display) | 69 / 69 passed, three consecutive runs, ~12 s each |
| `AgentWorkspace.IntegrationTests` | Real Claude Code 2.1.358 + Codex CLI 0.179.0 | 11 / 11 passed (40 s) |
| Application start | Real executable, isolated data directory | started, window responsive, closed cleanly, database `integrity_check = ok`, default team seeded, no provider warnings |
| Build | `dotnet build`, all projects | 0 warnings, 0 errors |

## Roadmap

### 1. Foundation
- [x] Solution and project structure as specified; Core has no outward references.
- [x] Domain model, task state machine with all twelve states, illegal transitions rejected — `CoreTests.State_machine_…`, `Store_persists_transitions_…` (Mock)
- [x] SQLite with WAL, foreign keys, migrations — `CoreTests.Database_uses_wal_…`
- [x] Canonical paths including links, containment checks — `CoreTests.Paths_are_canonical_…`, `AuthorizationTests.Link_inside_the_project_…`
- [x] Secret redaction — `CoreTests.Secrets_are_redacted`
- [x] Opening an existing repository creates no copy, branch, worktree or file — `CoreTests.Opening_an_existing_repository_…` (real Git repository)
- [x] Avalonia shell with the specified regions, dark/light theme, persisted layout settings — `DesktopTests.Shell_runs_…` (headless), application start

### 2. Claude Code adapter
- [x] Status, login, dynamic models and efforts; streaming; resume; interrupt; approvals; usage — `ClaudeRealTests` 5/5 (Real)
- [x] Malformed output, process exit, auth failure, idle timeout, cancellation, unavailable executable — `ClaudeAdapterTests` 12 tests (Mock transport + recorded fixtures)
- [x] No bypass flags, no token in arguments — `ClaudeAdapterTests.Arguments_enforce_denied_categories_…`

### 3. Codex adapter
- [x] App Server JSON-RPC: status, models, streaming, resume, interrupt, sandbox, approvals — `CodexRealTests` 5/5 (Real)
- [x] Fail closed on a weaker sandbox; user MCP servers disabled; model errors and exits visible — `CodexAdapterTests` 6 tests
- [x] Codex as coordinator refused (not verified, therefore not offered) — `CodexAdapterTests.Coordinator_role_is_refused_…`

### 4. Roles and teams
- [x] Agent templates, project overrides, duplication, teams with exactly one coordinator, validation against discovered models/efforts and effective policy — `DesktopTests.Settings_validate_roles_…`
- [x] Import/export of roles and teams with validation and ID remapping; session export (Markdown/JSON) — same test, `DesktopServiceTests.Session_export_…`
- [x] Default "Static Recompilation Team" (nine agents, versioned templates, reset, shared prompt, shared provider limit, background and exclusive tasks, review before completion) — `CoreTests.Default_team_matches_the_specification`, `DefaultAgentTests`, `DesktopTests.Settings_edit_scheduling_reset_built_in_agents_and_keep_the_shared_prompt_apart`
- [~] File pickers for import/export and the clipboard are wired but only exercised through the view-model layer (see NOT VERIFIED).

### 5. Delegation vertical slice
- [x] Real Claude coordinator → orchestrator MCP → real Codex worker writes a file → structured result → automatic continuation → `complete_workflow` — `RealDelegationTests` 1/1 (Real)
- [x] Same flow through the desktop shell with task card, worker tab and task detail — `DesktopTests.Shell_runs_a_delegation_end_to_end_and_shows_it` (Mock providers, real UI)

### 6. Scheduler (functional MVP)
- [x] Dependencies, cycle rejection, parallel readers, writer exclusion across projects, stable snapshot for reviews, cancellation propagation, concurrency limits, pause, no deadlock with one worker slot — `SchedulerTests` 9 tests
- [x] 100 sequential delegations without a round limit; exactly-once delivery; duplicate calls and events; failure cycles; non-progress stop; turn end is not completion; user input; no concurrent turns per session — `WorkflowTests` 9 tests

### 7. Monitoring
- [x] Live activity, task monitor with real counts and details, output panel, problems, approvals panel, status bar — `DesktopTests` (headless)
- [x] Notification rules: at most three toasts, deduplication with counts, persistent centre, dismiss-all, own layout row — `DesktopServiceTests.Notification_flood_…`, `DesktopTests.Ten_thousand_errors_…`
- [x] Large histories: virtualised, bounded, opens at the end — `DesktopTests.Large_history_is_virtualised_and_bounded`
- [~] Git changes panel (status and diff, read-only) is implemented on `GitReader`; the panel itself has no UI test.

### 8. Recovery
- [x] Crash during a write task: records kept, task `Interrupted`, no silent rerun, explicit user decision — `RecoveryTests.Crash_during_a_write_task_…`
- [x] Ambiguous delivery redelivered and marked; provider session resumed after restart; stale approvals never replayed; process identity = PID + start time — `RecoveryTests` (8 tests)
- [~] Recovery decisions are available in the task monitor (rerun / mark failed / mark completed); the buttons are not covered by a UI test.

### 9. Permission hardening
- [x] Denied approvals cannot execute; cross-project and cross-session calls cannot reach foreign tasks; workers get no coordinator tools; unauthenticated requests rejected — `AuthorizationTests` 5 tests, `RecoveryTests.Approval_denial_…`, `ClaudeRealTests.Ask_policy_…`, `CodexRealTests.Read_only_policy_…`
- [x] Chat sessions never get pre-approved writes — `WorkflowTests.Chat_sessions_never_get_pre_approved_writes_…`
- [ ] Open hardening items (documented in PROVIDERS.md): Git commit/push gating is pattern based; Codex reads outside the project are unrestricted; Codex native sub-agents and its `codex_apps` server are not disabled; Windows Job Objects are not used.

### 10. Release readiness
- [ ] Packaging / installers.
- [ ] Linux build and smoke test.
- [ ] Longer soak and performance runs beyond the tests above.
- [ ] User-facing documentation.

## Acceptance criteria (HANDOVER.md section 12)

| Criterion | Status | Evidence |
|---|---|---|
| Project opened without copy, worktree or branch | verified | `CoreTests.Opening_an_existing_repository_…`; UI test asserts the project directory stays empty |
| Existing authentication, no API fallback | verified | Real tests run on the CLI logins; adapters never read or pass API keys; auth failure classified (`ClaudeAdapterTests.Authentication_failure_…`) |
| Coordinator launches a worker and receives results automatically | verified (Real) | `RealDelegationTests` |
| 100 sequential delegations; genuine cycles detected | verified (Mock) | `WorkflowTests.One_hundred_sequential_…`, `Genuine_failure_cycles_…`, `Non_progress_loop_…`, `SchedulerTests.Dependency_cycle_…` |
| Dependency ordering, parallel reads, shared-root writer exclusion, cancellation | verified (Mock) | `SchedulerTests` |
| No deadlock with constrained concurrency | verified (Mock) | `SchedulerTests.Coordinator_waiting_does_not_deadlock_…` |
| Duplicate MCP calls / result events do not duplicate work | verified (Mock) | `WorkflowTests.Duplicate_tool_calls_…`, `Results_are_delivered_exactly_once_…` |
| Worker crash, malformed output, unavailable executable, auth failure, provider timeout handled visibly | verified (Mock transport) | `ClaudeAdapterTests`, `CodexAdapterTests`, `RecoveryTests.Worker_failures_are_visible_…` |
| App crash during a write preserves records, no silent rerun | verified (Mock, real database reopened) | `RecoveryTests.Crash_during_a_write_task_…` |
| Denied approvals and cross-project tool calls cannot execute | verified (Mock + Real for denial) | `AuthorizationTests`, `ClaudeRealTests`, `CodexRealTests` |
| 10,000 errors / large histories do not block the UI | verified (headless UI) | `DesktopTests.Ten_thousand_errors_…` (20,000 notifications from 8 threads; ≤ 3 toast controls, bounded list, UI-thread stall limit asserted), `Large_history_…` (6,000 messages) |
| Real tests distinguished from mocks; unverified marked | done | this file, PROVIDERS.md, skip reason "NOT VERIFIED" |

## NOT VERIFIED

* **Linux**: nothing was built or run on Linux.
* **Interactive use of the real application**: the real executable was started and closed, but no session was driven by hand through the
  window. The UI flows are verified headless with mock providers; the real providers are verified at the engine level. The combination
  "real window + real providers" has not been exercised.
* Native file pickers, clipboard, keyboard shortcuts and drag-resizing of panes (wired, not tested). Layout persistence across a restart is
  implemented but untested.
* Git changes panel and recovery buttons in the UI (the underlying services are tested).
* Codex as coordinator; Claude reasoning summaries (the provider sends none in this mode).
* Behaviour under provider rate limits beyond error classification.
* Runs longer than the tests (hours-long workflows, very large repositories).

## Known limitations

* The `Review` task state exists in the state machine but reviews are modelled as separate review tasks; the state is currently unused.
* Direct chats with an agent are not scheduled tasks; they are not lock-protected and run with the agent's policy.
* After reloading a chat, tool output is restored from the stored events, bounded in length.
* The backend observes changed files only in Git repositories; elsewhere only worker claims are available and are labelled as such.
* Verification results are worker claims; the backend does not run builds or tests itself.

## Blockers and open decisions

None blocking. Not done without explicit authorisation, as required: no `git init`, commit, push or publication; no parallel writers by
default; no credential storage; the orchestration service listens on loopback only.
