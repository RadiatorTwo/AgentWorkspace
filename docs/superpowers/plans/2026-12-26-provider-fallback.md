# Provider Fallback for Worker Tasks Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** Worker tasks keep running when a provider reaches its usage limit: they wait for the reset or restart on the next entry of the agent's fallback chain.

**Architecture:** Provider mappers turn limit data into a normalized `UsageLimitStatus` event and a `UsageLimit` error kind. `ProviderLimitTracker` keeps "blocked until" per provider. `TaskScheduler` picks the first usable chain entry at dispatch and requeues a task whose attempt was cut off by a limit.

**Tech Stack:** .NET / C#, Avalonia + CommunityToolkit.Mvvm (Desktop), SQLite (Microsoft.Data.Sqlite), xunit.v3.

**Spec:** `docs/superpowers/specs/2026-12-26-provider-fallback-design.md` — read it first; this plan does not repeat its reasoning.

## Global Constraints

- Scope is worker tasks only (everything dispatched by `TaskScheduler`). Coordinator and chat sessions must behave exactly as before, except that their limit events feed the tracker.
- Only the usage limit triggers a restart or a switch. Authentication, missing executable, unavailable model, crash, timeout, user interrupt: unchanged.
- Transient errors (429 bursts, "overloaded", Codex errors with `willRetry: true`) are never classified as `UsageLimit`.
- A fallback entry whose provider cannot enforce the agent's permission policy is never used (fail closed).
- Default cooldown without a reset time: 15 minutes. Reset time in the past or more than 8 days ahead counts as unknown.
- At most 5 automatic limit restarts per task. Limit-cut attempts do not count against `MaxAttemptsPerTask`.
- Block state is in memory only.
- Migrations are append-only: add a new script to `Migrations.Scripts`, never edit the first one.
- Provider behaviour that is not confirmed by a recording is marked `NotVerified` in `docs/PROVIDERS.md`.
- Tests are deterministic and use `MockProvider` / `TestHost` / `FakeTransport`; no test may call a real CLI.
- Git: work on a branch `provider-fallback` created from `main`. No `Co-Authored-By` or any AI attribution in commit messages. Do not push.
- Test command for all tasks: `dotnet test tests/AgentWorkspace.Tests/AgentWorkspace.Tests.csproj --filter "FullyQualifiedName~<TestName>"`; full run without `--filter` before each commit.

## Review Focus

1. A provider reports "reached" with no reset time, a past reset time, or one years ahead → blocked for the 15-minute cooldown, never forever. (Task 4)
2. The limit hits while the task is in `WaitingForApproval` → the task is requeued and the open approval disappears like on a normal session close. (Task 6)
3. The user cancels a task at the moment its attempt is cut off by a limit, or while it waits in the queue for the reset → the task ends `Cancelled` and is not restarted. (Task 6)
4. A fallback entry points to a provider that is registered but not installed, or names a model that provider does not have → the task fails with the provider's visible reason; it is not treated as a limit and not silently skipped. (Task 5)
5. The reset time is on another day (weekly window) → every place that shows it includes the day, not only `HH:mm`. (Task 5, Task 9)

---

### Task 1: Core contracts and persistence

**Files:**
- Modify: `src/AgentWorkspace.Core/Domain/Models.cs` (`AgentDefinition`)
- Modify: `src/AgentWorkspace.Core/Providers/AgentEvents.cs`, `src/AgentWorkspace.Core/Providers/Contracts.cs`
- Modify: `src/AgentWorkspace.Core/Tasks/TaskModels.cs`, `src/AgentWorkspace.Core/Tasks/TaskStateMachine.cs`
- Modify: `src/AgentWorkspace.Persistence/Migrations.cs`, `Stores.cs` (`AgentStore`), `TaskStore.cs`
- Test: `tests/AgentWorkspace.Tests/CoreTests.cs`, new `tests/AgentWorkspace.Tests/FallbackPersistenceTests.cs`

**Interfaces — Produces:**

```csharp
// Models.cs
public sealed record AgentFallback(string ProviderId, string Model = "", string Effort = "");
// AgentDefinition:
public IReadOnlyList<AgentFallback> Fallbacks { get; init; } = [];

// AgentEvents.cs
/// Scope: the provider's limit bucket (Codex limitId, Claude rateLimitType), "" if none.
public sealed record UsageLimitStatus(string Scope, bool Reached, DateTimeOffset? ResetsAt, string RawJson) : AgentEvent;

// Contracts.cs: ProviderErrorKind gains UsageLimit (append before Other is not required; append at the end)

// TaskModels.cs
// TaskRecord:
public int LimitRestarts { get; init; }
public string? ContinuesTaskId { get; init; }
public int CountedAttempts => AttemptCount - LimitRestarts;
// TaskAttempt:
public bool LimitCut { get; init; }
public IReadOnlyList<string> ObservedChangedFiles { get; init; } = [];
```

- `TaskStateMachine`: `Running`, `WaitingForApproval`, `WaitingForInput` each gain `Queued`.
- Migration script 2: `agents.fallbacks_json TEXT NOT NULL DEFAULT '[]'`, `tasks.limit_restarts INTEGER NOT NULL DEFAULT 0`, `tasks.continues_task_id TEXT`, `task_attempts.limit_cut INTEGER NOT NULL DEFAULT 0`, `task_attempts.observed_json TEXT NOT NULL DEFAULT '[]'`.
- `ITaskStore.TransitionAsync`'s mutate callback must be able to persist `LimitRestarts` and a `WorkerSessionId` set to `null` (extend the UPDATE at `TaskStore.cs:102`).

- [ ] **Step 1: Write failing tests**

```csharp
// CoreTests.cs
[Theory]
[InlineData(TaskState.Running)] [InlineData(TaskState.WaitingForApproval)] [InlineData(TaskState.WaitingForInput)]
public void Active_states_can_return_to_queue(TaskState from) => Assert.True(TaskStateMachine.CanTransition(from, TaskState.Queued));

[Fact] public void Completed_still_cannot_be_requeued() => Assert.False(TaskStateMachine.CanTransition(TaskState.Completed, TaskState.Queued));

// FallbackPersistenceTests.cs (use TestHost.StartAsync() for a real SQLite database)
[Fact] public async Task Agent_fallbacks_round_trip_in_order()
// upsert agent with Fallbacks = [new("mockw2","m","high"), new("mockw","","")] → GetAgentAsync returns the same two entries in the same order

[Fact] public async Task Agent_row_written_without_fallbacks_column_reads_as_empty_list()
// insert into agents with raw SQL naming only the pre-existing columns → Fallbacks is empty

[Fact] public async Task Attempt_limit_cut_and_observed_files_round_trip()
// UpdateAttemptAsync(a with { LimitCut = true, ObservedChangedFiles = ["a.cs","b.cs"] }) → ListAttemptsAsync returns both

[Fact] public async Task Transition_persists_limit_restarts_and_cleared_session()
// TransitionAsync(id, Queued, "r", x => x with { LimitRestarts = 2, WorkerSessionId = null }) from Running → GetTaskAsync has LimitRestarts 2, WorkerSessionId null, CountedAttempts == AttemptCount - 2
```

- [ ] **Step 2: Run them, expect compile errors / FAIL**
- [ ] **Step 3: Implement the types, the migration and the store mappings above**
- [ ] **Step 4: Run the full test suite, expect PASS** (existing tests that enumerate `TaskStateMachine.Transitions` may need their expected table updated)
- [ ] **Step 5: Commit** — `Add fallback chain, limit status event and limit-restart fields to the core model`

---

### Task 2: Codex limit detection

**Files:**
- Modify: `src/AgentWorkspace.Providers.Codex/CodexEventMapper.cs`
- Create: `tests/fixtures/codex_usage_limit.jsonl`
- Test: `tests/AgentWorkspace.Tests/AdapterTests.cs`

**Interfaces:**
- Consumes: `UsageLimitStatus`, `ProviderErrorKind.UsageLimit` (Task 1).
- Produces: `public static DateTimeOffset? CodexEventMapper.ParseRetryTime(string message, DateTimeOffset now, TimeZoneInfo zone)`.

Behaviour:
- `account/rateLimits/updated`: read `params.rateLimits`. If `primary` and `secondary` are both `null`, yield nothing (it stays a `RawDiagnostic` as today). Otherwise yield `UsageLimitStatus(Scope: limitId, Reached: any non-null window has usedPercent >= 100, ResetsAt: the latest resetsAt among exhausted windows, else null, RawJson)`. `rateLimitReachedType` is ignored. Remember in mapper state whether an exhausted window was seen in this session.
- `ClassifyError`: `UsageLimit` when `codexErrorInfo` contains `usagelimit` (case-insensitive) or the message contains `hit your usage limit`. Check the message with `’` and `'` both accepted (match on `hit your usage limit` only, so the apostrophe never matters).
- `error` with `willRetry: true` is never `UsageLimit` (downgrade to `Other`).
- When a non-retry error classifies as `UsageLimit` and no exhausted window was seen in this session, additionally yield `UsageLimitStatus("", true, ParseRetryTime(msg, now, TimeZoneInfo.Local), "")` before the `ProviderError`.
- `ParseRetryTime`: finds `try again at <h:mm AM/PM>`; returns the next occurrence of that local time after `now`; returns null if absent or unparsable (including forms with a date).

Fixture `codex_usage_limit.jsonl`, in the format of the existing codex fixtures (JSON-RPC notifications). The two `rateLimits` lines are real captures; the `error` and `turn/completed` lines are constructed around the real message text. The JSONL itself gets no comment; Task 10 records this in `docs/PROVIDERS.md`:

```
{"method":"account/rateLimits/updated","params":{"rateLimits":{"limitId":"codex","limitName":null,"normalModelSlug":null,"primary":{"usedPercent":100,"windowDurationMins":300,"resetsAt":1798320846},"secondary":{"usedPercent":18,"windowDurationMins":10080,"resetsAt":1798849214},"credits":{"hasCredits":false,"unlimited":false,"balance":"0"},"individualLimit":null,"spendControlReached":null,"planType":"plus","rateLimitReachedType":null}}}
{"method":"account/rateLimits/updated","params":{"rateLimits":{"limitId":"premium","limitName":null,"normalModelSlug":null,"primary":null,"secondary":null,"credits":{"hasCredits":false,"unlimited":false,"balance":"0"},"individualLimit":null,"spendControlReached":null,"planType":"plus","rateLimitReachedType":null}}}
{"method":"error","params":{"error":{"message":"You’ve hit your usage limit. Upgrade to Pro (https://chatgpt.com/explore/pro), visit https://chatgpt.com/settings/usage to purchase more credits or try again at 10:34 PM."},"willRetry":false}}
{"method":"turn/completed","params":{"turn":{"status":"failed","error":{"message":"You’ve hit your usage limit. Upgrade to Pro (https://chatgpt.com/explore/pro), visit https://chatgpt.com/settings/usage to purchase more credits or try again at 10:34 PM."}}}}
```

- [ ] **Step 1: Write failing tests** (map the fixture's notifications with the existing `Notifications(fixture)` helper)

```csharp
[Fact] public void Codex_exhausted_window_is_reported_with_its_reset_time()
// first line → single UsageLimitStatus: Scope "codex", Reached true, ResetsAt == DateTimeOffset.FromUnixTimeSeconds(1798320846)

[Fact] public void Codex_bucket_without_windows_reports_nothing()
// second line → no UsageLimitStatus

[Fact] public void Codex_window_below_100_percent_reports_not_reached()
// rateLimits line from codex_chat.jsonl (usedPercent 45) → Reached false, ResetsAt null, Scope "codex"

[Fact] public void Codex_usage_limit_error_is_classified_and_fails_the_turn()
// whole fixture → exactly one ProviderError with Kind UsageLimit, then TurnCompleted Failed; no second UsageLimitStatus from the error (a window was seen)

[Fact] public void Codex_usage_limit_error_without_window_data_reports_status_from_text()
// only lines 3-4 → UsageLimitStatus(Scope "", Reached true) precedes the ProviderError

[Theory]
[InlineData("Rate limit reached, retrying", false)] [InlineData("The model is overloaded", false)]
[InlineData("You've hit your usage limit. Try again at 9:05 AM.", true)]
public void Codex_only_the_usage_limit_text_classifies_as_limit(string msg, bool limit)
// (CodexEventMapper.ClassifyError("", msg) == ProviderErrorKind.UsageLimit) == limit

[Fact] public void Codex_retrying_error_is_never_a_usage_limit()
// error notification with the limit text and willRetry true → ProviderError.Kind != UsageLimit

[Fact] public void ParseRetryTime_gives_the_next_occurrence_of_the_local_time()
// now = 2026-12-26 22:04 +01:00, "try again at 10:34 PM." → 2026-12-26 22:34 +01:00
// now = 2026-12-26 23:00 +01:00, same text → 2026-12-27 22:34 +01:00
// "try again later" → null
```

- [ ] **Step 2: Run, expect FAIL**
- [ ] **Step 3: Implement**
- [ ] **Step 4: Run, expect PASS**
- [ ] **Step 5: Commit** — `Detect the Codex usage limit from window data and the limit message`

---

### Task 3: Claude Code limit detection

**Files:**
- Modify: `src/AgentWorkspace.Providers.Claude/ClaudeEventMapper.cs`
- Test: `tests/AgentWorkspace.Tests/AdapterTests.cs`

Behaviour:
- New `case "rate_limit_event"`: read `rate_limit_info`; yield `UsageLimitStatus(Scope: rateLimitType, Reached: status == "rejected", ResetsAt: from resetsAt epoch seconds when Reached, else null, RawJson)`. Keep "last status was rejected" in mapper state.
- `ClassifyError(message)`: `UsageLimit` when the message contains `usage limit reached`, or contains both `hit your` and `limit`. Not for messages that only contain `rate limit` or `overloaded`.
- In the `result` error branch: if the last `rate_limit_event` was rejected, the error kind is `UsageLimit` regardless of the text.
- The value `"rejected"` and the error texts are not confirmed by a recording (only `"allowed"` was recorded). Task 10 documents that.

- [ ] **Step 1: Write failing tests**

```csharp
[Fact] public void Claude_allowed_rate_limit_event_reports_not_reached()
// the rate_limit_event line of claude_chat.jsonl → UsageLimitStatus Scope "five_hour", Reached false

[Fact] public void Claude_rejected_rate_limit_event_reports_reached_with_reset_time()
// same line with "status":"rejected" → Reached true, ResetsAt == FromUnixTimeSeconds(1798308600)

[Fact] public void Claude_result_error_after_rejected_status_is_a_usage_limit()
// rejected rate_limit_event, then a result line with is_error true and result "API Error" → ProviderError.Kind == UsageLimit

[Theory]
[InlineData("Claude AI usage limit reached|1798308600", true)]
[InlineData("You've hit your session limit · resets 3pm", true)]
[InlineData("API Error: 429 rate limit exceeded", false)]
[InlineData("API Error: 529 Overloaded", false)]
public void Claude_classifies_only_usage_limit_texts_as_limit(string msg, bool limit)
```

- [ ] **Step 2: Run, expect FAIL**
- [ ] **Step 3: Implement**
- [ ] **Step 4: Run, expect PASS**
- [ ] **Step 5: Commit** — `Detect the Claude Code usage limit from rate limit events`

---

### Task 4: ProviderLimitTracker and its feed

**Files:**
- Create: `src/AgentWorkspace.Orchestration/ProviderLimitTracker.cs`
- Modify: `src/AgentWorkspace.Orchestration/OrchestrationEvents.cs` (`OrchestrationOptions`), `ServiceRegistration.cs`, `LiveSessionManager.cs`
- Test: new `tests/AgentWorkspace.Tests/ProviderLimitTrackerTests.cs`

**Interfaces:**
- Consumes: `UsageLimitStatus`, `ProviderErrorKind.UsageLimit`.
- Produces:

```csharp
// OrchestrationOptions
public TimeSpan UsageLimitCooldown { get; set; } = TimeSpan.FromMinutes(15);
public int MaxUsageLimitRestarts { get; set; } = 5;

public sealed class ProviderLimitTracker(IClock clock, OrchestrationOptions options, INotificationSink notify) : IDisposable
{
    public void Report(string providerId, UsageLimitStatus status);
    /// A limit error without usable status data: blocks for the cooldown unless a longer block exists.
    public void ReportLimitError(string providerId);
    /// Null when the provider is not blocked or its block has expired.
    public DateTimeOffset? BlockedUntil(string providerId);
    /// Raised with the provider ID when a block is set, extended, cleared, or expires.
    public event Action<string>? Changed;
}
```

Rules:
- State is per `(providerId, Scope)`. `BlockedUntil` is the latest unexpired block over all scopes of the provider.
- `Reached` with `ResetsAt` null, `<= now`, or `> now + 8 days` → `now + UsageLimitCooldown`.
- `Reached == false` clears that scope only.
- `ReportLimitError` uses scope `"error"`.
- Expiry raises `Changed` by itself (a timer per pending expiry; cancel on `Dispose`).
- First transition of a provider from free to blocked sends one `Warning` notification: title `"{providerId}: usage limit reached"`, detail `"Blocked until {local time}"`, source = provider ID. Extending an existing block sends none.
- Registered as singleton in `AddAgentWorkspace`.

`LiveSessionManager` (constructor gains `ProviderLimitTracker limits`):
- `HandleEventAsync`: `UsageLimitStatus s` → `limits.Report(live.ProviderId, s)`; `ProviderError { Kind: UsageLimit }` → `limits.ReportLimitError(live.ProviderId)` in addition to what it does today.
- `EnsureStartedAsync`: a `ProviderException` with `Kind == UsageLimit` from `StartSessionAsync` → `limits.ReportLimitError(provider.Id)`, then rethrow.
- This applies to every session kind.

- [ ] **Step 1: Write failing tests** (clock: a settable test `IClock`; options with `UsageLimitCooldown = 300 ms` where expiry is awaited)

```csharp
[Fact] public void Reached_with_reset_time_blocks_until_then()
[Fact] public void Reached_without_reset_time_blocks_for_the_cooldown()
[Theory] [InlineData(-60)] [InlineData(9 * 24 * 3600)]
public void Implausible_reset_time_falls_back_to_the_cooldown(int secondsFromNow)
[Fact] public void Not_reached_clears_only_its_own_scope()
// Report("p", ("codex", true, t1)), Report("p", ("other", true, t2 > t1)), Report("p", ("codex", false)) → BlockedUntil == t2
[Fact] public void Limit_error_does_not_shorten_a_longer_block()
[Fact] public async Task Expiry_raises_Changed_and_unblocks()
// cooldown 300 ms, ReportLimitError("p") → Changed("p") fires again within 2 s and BlockedUntil("p") is null
[Fact] public void Only_the_first_block_of_a_provider_notifies()
// two Reports reached → CollectingSink holds exactly one "usage limit reached" warning
[Fact] public async Task Coordinator_session_limit_event_blocks_the_provider()
// TestHost: Coordinator.Handler yields UsageLimitStatus("x", true, now+1h) then a completed turn → tracker.BlockedUntil("mockc") != null
```

- [ ] **Step 2: Run, expect FAIL**
- [ ] **Step 3: Implement**
- [ ] **Step 4: Run, expect PASS**
- [ ] **Step 5: Commit** — `Track usage limit blocks per provider`

---

### Task 5: Entry selection at dispatch

**Files:**
- Create: `src/AgentWorkspace.Orchestration/FallbackSelector.cs`
- Modify: `src/AgentWorkspace.Orchestration/TaskScheduler.cs` (constructor, `LoopAsync`/`StartAsync`, `DispatchQueuedAsync`, `DispatchAsync`)
- Modify: `tests/AgentWorkspace.Tests/Support/TestHost.cs`, `Support/MockProvider.cs`
- Test: new `tests/AgentWorkspace.Tests/FallbackSchedulerTests.cs`

**Interfaces:**
- Consumes: `AgentFallback`, `ProviderLimitTracker.BlockedUntil/Changed`.
- Produces:

```csharp
public sealed record EntryChoice
{
    public AgentFallback? Entry { get; init; }            // null: nothing usable
    public bool ReusesSession { get; init; }               // true only when chosen via the existing session's provider (Task 7)
    public IReadOnlyList<(string ProviderId, DateTimeOffset Until)> Blocked { get; init; } = [];
    public string? PrimaryProblem { get; init; }           // why the primary entry is unusable, when it is not merely blocked
}
public static class FallbackSelector
{
    public static EntryChoice Choose(AgentDefinition agent, AgentSessionRecord? existingSession, IProviderRegistry providers, ProviderLimitTracker limits);
    public static string FormatUntil(DateTimeOffset until, DateTimeOffset now);   // "14:30" today, "Mon 14:30" otherwise, local time
}
// Test support
public MockProvider Worker2 { get; } = new("mockw2");                  // TestHost, registered like Worker
public List<UnenforceableItem> Unenforceable { get; } = [];           // MockProvider; returned by DescribeEffectivePolicy (use the real item type of EffectivePolicy)
```

Rules:
- Chain = primary `(agent.ProviderId, agent.Model, agent.Effort)` followed by `agent.Fallbacks`.
- An entry is usable when its provider is registered, `limits.BlockedUntil` is null, and `DescribeEffectivePolicy(agent.Permissions)` has no unenforceable item.
- In this task `existingSession` is ignored (always pass it through; Task 7 gives it meaning). `ReusesSession` is true when `existingSession?.ProviderId == Entry.ProviderId`.
- Scheduler, in `DispatchQueuedAsync` after the agent/project lookup:
  - no entry and `Blocked` non-empty → wait reason, `continue`. Label `"Provider at usage limit"` for a chain of one, `"All providers at usage limit"` otherwise. Detail: `"{provider} until {FormatUntil}"` joined with `", "`.
  - no entry and nothing blocked → `FinishWithoutRunAsync(t, Failed, "failed", PrimaryProblem)`.
  - otherwise the effective agent is `agent with { ProviderId = e.ProviderId, Model = e.Model, Effort = e.Effort }`; the per-provider slot check, `Running.ProviderId` and `DispatchAsync` use it. A full slot is a wait, never a skip to the next entry.
- `DispatchAsync`: reuse the task's session only if `ReusesSession`; otherwise create a new `AgentSessionRecord` for the effective provider and set it as `WorkerSessionId`. The old record is left untouched.
- `limits.Changed` → `Signal()` (subscribe in `StartAsync`, unsubscribe on dispose).
- A skipped unusable entry is logged at warning level once per dispatch pass; no notification.

- [ ] **Step 1: Write failing tests** (agents created with `h.Agent(id) with { Fallbacks = [new("mockw2")] }`; block with `tracker.Report("mockw", new UsageLimitStatus("t", true, until, ""))`)

```csharp
[Fact] public async Task Free_primary_is_used()
// → Worker.TurnCount == 1, Worker2.TurnCount == 0
[Fact] public async Task Blocked_primary_dispatches_to_the_first_fallback()
// → Worker2.TurnCount == 1; the task's session record has ProviderId "mockw2"; task Completed
[Fact] public async Task Unenforceable_fallback_is_skipped()
// primary mockw blocked, fallbacks [mockw2] and Worker2.Unenforceable non-empty → task stays Queued with label "All providers at usage limit",
// Detail names only mockw; Worker2.TurnCount == 0
[Fact] public async Task Unenforceable_primary_falls_through_to_a_usable_fallback()
// primary mockw2 with Unenforceable non-empty, nothing blocked, fallbacks [mockw] → task Completed on Worker
[Fact] public async Task All_blocked_task_waits_with_reason_and_starts_after_expiry()
// both blocked for 400 ms → WaitReason(task).Label == "All providers at usage limit", Detail contains "mockw" and "mockw2"; then task reaches Completed without any further call
[Fact] public async Task Agent_without_fallbacks_waits_for_its_provider()
// no fallbacks, mockw blocked 400 ms → Label "Provider at usage limit"; state never Failed; Completed after expiry
[Fact] public async Task Primary_is_used_again_once_its_block_expired()
// first task runs on mockw2 while mockw is blocked; after expiry a second task runs on mockw
[Fact] public async Task Slot_accounting_uses_the_chosen_provider()
// PerProviderConcurrency = 1, mockw blocked, two tasks with gate → only one runs on mockw2, the other waits with label "Waiting for free slot" and Detail naming mockw2
[Fact] public async Task Unknown_only_provider_fails_the_task_with_its_reason()
// agent with ProviderId "nope", no fallbacks → Failed, StateReason contains "nope"
[Fact] public async Task Fallback_with_unknown_model_fails_visibly_and_is_not_a_limit()
// mockw blocked, fallback new("mockw2", "no-such-model", "impossible-effort") → task Failed with the resolver's message; LimitRestarts == 0   (Review Focus 4)
[Fact] public void FormatUntil_includes_the_day_when_not_today()
// now = Sat 22:00 local, until = Mon 14:30 local → contains "14:30" and the abbreviated day name; same-day → exactly "HH:mm"   (Review Focus 5)
```

- [ ] **Step 2: Run, expect FAIL**
- [ ] **Step 3: Implement**
- [ ] **Step 4: Run the full suite, expect PASS**
- [ ] **Step 5: Commit** — `Pick the first usable provider entry when dispatching a task`

---

### Task 6: Restart of a task cut off by a limit

**Files:**
- Modify: `src/AgentWorkspace.Orchestration/TaskScheduler.cs` (`DispatchAsync`, `RunTaskAsync`, `RetryAsync`), `Prompts.cs` (`WorkerTask`), `OrchestratorToolHandler.cs:93`, `Prompts.cs:71`
- Test: `tests/AgentWorkspace.Tests/FallbackSchedulerTests.cs`

**Interfaces:**
- Consumes: everything from Tasks 1, 4, 5.
- Produces: `Prompts.WorkerTask(TaskRecord t, IReadOnlyList<(TaskRecord Task, TaskResult? Result)> prerequisites, bool afterLimitCut = false, (TaskRecord Task, TaskResult? Result)? continues = null)` (the last parameter is used in Task 7; add it now).

Rules for `RunTaskAsync`:
- A limit cut is: the session start threw `ProviderException` with `Kind == UsageLimit`, or the turn ended `Failed` and a `ProviderError` with `Kind == UsageLimit` was observed during it. It is not a limit cut when `entry.CancelReason != null`, `entry.UserInterrupt` or `entry.TimedOut`.
- On a limit cut with `t.LimitRestarts < options.MaxUsageLimitRestarts`:
  1. compute observed changed files exactly as the normal finalization does;
  2. `UpdateAttemptAsync(attempt with { State = Failed, LimitCut = true, ObservedChangedFiles = ..., Error = "usage limit reached on {providerId}" + (blockedUntil != null ? $" (resets {FormatUntil})" : ""), FinishedAt = now })`;
  3. `live.CloseAsync(session.Id)` regardless of `CloseWorkerSessionsAfterTask`;
  4. `TransitionAsync(t.Id, Queued, $"restarted after usage limit on {providerId}", x => x with { WorkerSessionId = null, LimitRestarts = x.LimitRestarts + 1 })`; if it throws `IllegalTransitionException` (task was cancelled meanwhile) leave the task as it is;
  5. remove from `_running`, `RaiseTaskChanged`, `Signal()`.
  No `SaveResultAsync`, no `RaiseFinished`, no `CancelDependentsAsync`.
- On a limit cut with the guard reached: normal failed finalization with reason `"usage limit reached on {providerId}; gave up after {MaxUsageLimitRestarts} automatic restarts"`.
- Normal finalization merges `ObservedChangedFiles` of all the task's `LimitCut` attempts into the result's `ObservedChangedFiles`.
- `DispatchAsync`: if the task's latest attempt is `LimitCut`, pass `afterLimitCut: true` to the prompt and send a `Warning` notification: title `"Task restarted after usage limit"`, detail `"{task title}: {previous provider} → {chosen provider}"` (previous provider from the cut attempt's session record).
- `Prompts.WorkerTask` with `afterLimitCut`: appends a section stating that a previous attempt was cut off by a provider usage limit, may have left partial changes, and that the current state of the files must be inspected before continuing.
- `RetryAsync`: the budget check and its message use `t.CountedAttempts`. `OrchestratorToolHandler.cs:93` (`attempts`) and `Prompts.cs:71` (`attempt`) report `CountedAttempts`.
- Update the XML comment on `RetryAsync` ("Never automatic") to name the usage-limit restart as the one exception.

Test helper: a worker handler that yields `new ProviderError(ProviderErrorKind.UsageLimit, "limit")` then `new TurnCompleted(TurnOutcome.Failed, "", "limit")` on `mockw`, while `mockw2` completes normally.

- [ ] **Step 1: Write failing tests**

```csharp
[Fact] public async Task Limit_during_turn_restarts_the_task_on_the_fallback()
// → task Completed; attempts: #1 Failed, LimitCut, Error starts with "usage limit reached on mockw"; #2 Completed on a session with ProviderId "mockw2";
//   two different session records; LimitRestarts == 1; CountedAttempts == 1
[Fact] public async Task Limit_cut_delivers_nothing_until_the_real_end()
// count TaskFinished invocations and rows in deliveries for the task → exactly 1 each, after completion
[Fact] public async Task Restarted_prompt_warns_about_partial_changes()
// second prompt (captured in Worker2 handler) contains "usage limit" and "partial"
[Fact] public async Task Write_task_is_restarted_without_a_recovery_decision()
// intent write → Completed via mockw2, never in Interrupted
[Fact] public async Task User_interrupt_of_a_write_task_still_needs_a_decision()
// InterruptAsync on a running write task → Interrupted; RetryAsync(userDecision: false) throws "recovery_decision_required"
[Fact] public async Task Limit_at_session_start_restarts_too()
// Worker.StartFailure = _ => new ProviderException(ProviderErrorKind.UsageLimit, "limit") → Completed via mockw2
[Fact] public async Task Agent_without_fallbacks_restarts_on_the_same_provider_with_a_fresh_session()
// cooldown 300 ms; first turn on mockw is a limit cut, second completes → 2 MockSessions on Worker, the second with ResumeProviderSessionId == null
[Fact] public async Task Restart_guard_fails_the_task_after_five_restarts()
// cooldown 50 ms, mockw always limit-cuts, no fallbacks → Failed, StateReason contains "gave up after 5", LimitRestarts == 5, attempts == 6
[Fact] public async Task Limit_cut_attempts_do_not_use_the_retry_budget()
// MaxAttemptsPerTask = 2; one limit cut, then the fallback fails normally → RetryAsync(userDecision: false) succeeds (CountedAttempts == 1)
[Fact] public async Task Files_changed_by_a_cut_attempt_appear_in_the_final_result()
// write task in a git root; handler on mockw writes a.txt then limit-cuts; mockw2 writes b.txt → result.ObservedChangedFiles contains both
[Fact] public async Task Limit_while_waiting_for_approval_requeues_and_drops_the_approval()   // Review Focus 2
// handler raises ApprovalRequested, then (without an answer) ProviderError UsageLimit + TurnCompleted Failed → task Completed via mockw2; no pending approval left for the first session
[Fact] public async Task Cancel_wins_over_a_limit_cut()                                        // Review Focus 3
// cancel the task, then let the handler emit the limit error → final state Cancelled, LimitRestarts == 0, Worker2.TurnCount == 0
[Fact] public async Task Task_waiting_for_the_reset_can_be_cancelled()                         // Review Focus 3
// no fallbacks, provider blocked 1 h → CancelAsync → Cancelled; nothing dispatched
```

- [ ] **Step 2: Run, expect FAIL**
- [ ] **Step 3: Implement**
- [ ] **Step 4: Run the full suite, expect PASS**
- [ ] **Step 5: Commit** — `Restart a task automatically when a usage limit cuts off its attempt`

---

### Task 7: Follow-up tasks across providers

**Files:**
- Modify: `src/AgentWorkspace.Orchestration/OrchestratorToolHandler.cs` (`FollowUpAsync`), `FallbackSelector.cs`, `TaskScheduler.cs` (`RunTaskAsync` prompt building), `Prompts.cs`
- Test: `tests/AgentWorkspace.Tests/FallbackSchedulerTests.cs`

**Interfaces:**
- Consumes: `TaskRecord.ContinuesTaskId`, `EntryChoice.ReusesSession`, `Prompts.WorkerTask(..., continues)`.

Rules:
- `FollowUpAsync` sets `ContinuesTaskId = source.Id`.
- `FallbackSelector.Choose` with `existingSession != null`: if the session's provider is usable (same three conditions), choose it first, whatever its position and also if it is no longer in the chain. Model/effort: the chain entry for that provider if one exists, else the session record's `Model`/`Effort`. `ReusesSession = true`.
- Otherwise normal selection, `ReusesSession = false`.
- When a task with `ContinuesTaskId` runs in a session that is not the reused one, the prompt gets `continues: (source task, its latest result)`. `Prompts.WorkerTask` renders it as a section before the task's own instructions: the source task's title, its instructions and the result's summary and evidence (clip each with `Prompts.Clip(…, 4000)`), introduced by a sentence that this message continues that earlier task, which ran in a session that is not available here.
- When the session is reused, the prompt is unchanged from today.

- [ ] **Step 1: Write failing tests**

```csharp
[Fact] public async Task Follow_up_stays_on_the_sessions_provider_even_when_the_primary_is_free()
// task ran on mockw2 (mockw was blocked), block cleared, send_agent_message → follow-up runs on Worker2 with ResumeProviderSessionId set; prompt does not contain the source instructions
[Fact] public async Task Follow_up_on_a_blocked_session_provider_gets_a_fresh_session_with_the_source_context()
// task ran on mockw; block mockw; follow-up → runs on Worker2, ResumeProviderSessionId null, prompt contains the source task's instructions ("do A") and its result summary ("did A")
[Fact] public async Task Follow_up_prefers_its_session_provider_after_it_left_the_chain()
// task ran on mockw2 via fallback; agent updated to Fallbacks = [] ; follow-up → runs on Worker2
[Fact] public async Task Follow_up_cut_off_by_a_limit_keeps_the_source_context_on_restart()
// follow-up on mockw limit-cuts → restart on mockw2 has both the partial-changes note and the source context
```

- [ ] **Step 2: Run, expect FAIL**
- [ ] **Step 3: Implement**
- [ ] **Step 4: Run the full suite, expect PASS**
- [ ] **Step 5: Commit** — `Keep follow-ups on their session's provider and carry context when it is blocked`

---

### Task 8: Agent editor — fallback list

**Files:**
- Modify: `src/AgentWorkspace.Desktop/ViewModels/SettingsViewModel.cs` (agent editor view model, `FillOptions`, validation at `:270-295`, `ToDefinition` at `:93`)
- Modify: `src/AgentWorkspace.Desktop/Views/SettingsWindow.axaml`
- Test: `tests/AgentWorkspace.Tests/DesktopTests.cs`

**Interfaces — Produces:**

```csharp
public sealed partial class FallbackRowViewModel : ObservableObject
{
    [ObservableProperty] private string _providerId;
    [ObservableProperty] private string _model;
    [ObservableProperty] private string _effort;
    public ObservableCollection<string> ModelOptions { get; }
    public ObservableCollection<string> EffortOptions { get; }
    public AgentFallback ToFallback();
}
// agent editor view model
public ObservableCollection<FallbackRowViewModel> Fallbacks { get; }
[RelayCommand] void AddFallback();                         // new row: first provider ID that differs from the primary, else the primary
[RelayCommand] void RemoveFallback(FallbackRowViewModel row);
[RelayCommand] void MoveFallbackUp(FallbackRowViewModel row);
[RelayCommand] void MoveFallbackDown(FallbackRowViewModel row);
```

Rules:
- Any change to the list marks the agent dirty exactly like the existing fields (`Touch()`).
- Row options come from the same per-provider model cache as the primary row; changing a row's provider refills its options and clears model/effort values the new provider does not offer.
- Validation per row reuses the primary's checks (unknown provider, unsupported model/effort, unenforceable policy). Row problems are listed as warnings prefixed `"Fallback {n}: "` and never block saving.
- Layout as sketched in the spec ("What the user sees"): section title `Fallbacks`, hint `Used for worker tasks when a provider is at its usage limit.`, rows with provider / model / effort and ↑ ↓ ✕ buttons, `+ Add fallback`.
- For `RoleType == Coordinator` an additional hint line: `Fallbacks currently apply to worker tasks only.`

- [ ] **Step 1: Write failing tests** (follow the construction pattern of the existing settings tests in `DesktopTests.cs`)

```csharp
[Fact] public async Task Agent_editor_loads_and_saves_fallbacks_in_order()
// agent with Fallbacks [A,B] → editor rows A,B; MoveFallbackUp(B) → ToDefinition().Fallbacks == [B,A]
[Fact] public async Task Adding_and_removing_a_fallback_marks_the_agent_dirty()
[Fact] public async Task Changing_a_rows_provider_refills_its_model_options()
[Fact] public async Task Unusable_fallback_is_a_warning_and_does_not_block_saving()
// row with unknown provider "nope" → problems contain "Fallback 1:" and saving succeeds
```

- [ ] **Step 2: Run, expect FAIL**
- [ ] **Step 3: Implement view model and XAML**
- [ ] **Step 4: Run, expect PASS; start the app once and check the section renders and saves (`dotnet run --project src/AgentWorkspace.Desktop`)**
- [ ] **Step 5: Commit** — `Edit an agent's fallback chain in the settings`

---

### Task 9: Task monitor and provider information

**Files:**
- Modify: `src/AgentWorkspace.Desktop/ViewModels/PanelViewModels.cs` (`:51` task row meta, `:147-180` task detail), `SettingsViewModel.cs` (`ProviderInfoViewModel`), `Views/SettingsWindow.axaml`
- Test: `tests/AgentWorkspace.Tests/DesktopTests.cs`

Rules:
- Task row meta: when the task's current worker session runs on a provider other than the agent's primary, append ` · on {providerId}`.
- Task detail, attempt list: each line additionally shows provider and model of the attempt's session; a `LimitCut` attempt is labelled `cut off by usage limit` instead of its bare state, followed by its error text.
- `ProviderInfoViewModel` gets an observable `LimitText`: `"At usage limit until {FormatUntil}"` while `ProviderLimitTracker.BlockedUntil` is set, else empty; updated on `ProviderLimitTracker.Changed` through the UI pump. Shown in the provider card when not empty.
- The wait reason for blocked providers needs no UI work: it flows through the existing `QueueWait` display.

- [ ] **Step 1: Write failing tests**

```csharp
[Fact] public async Task Task_row_names_the_provider_when_it_is_not_the_primary()
// task completed on mockw2 with primary mockw → row Meta contains "on mockw2"; a task on its primary does not contain " on "
[Fact] public async Task Attempt_history_marks_limit_cut_attempts_and_shows_their_provider()
// detail markdown contains "cut off by usage limit" and "mockw" for #1 and "mockw2" for #2
[Fact] public async Task Provider_info_shows_and_clears_the_limit_text()
// Report reached → LimitText starts with "At usage limit until"; Report not reached → ""
[Fact] public async Task Provider_limit_text_includes_the_day_for_a_later_day()   // Review Focus 5
// block until now + 3 days → LimitText contains the abbreviated day name
```

- [ ] **Step 2: Run, expect FAIL**
- [ ] **Step 3: Implement**
- [ ] **Step 4: Run the full suite, expect PASS**
- [ ] **Step 5: Commit** — `Show fallback use and usage limit blocks in the task monitor and provider info`

---

### Task 10: Documentation

**Files:**
- Modify: `docs/PROVIDERS.md`, `docs/ARCHITECTURE.md`, `docs/MCP_TOOLS.md` (only if it describes `attempts`)

- [ ] **Step 1: `docs/PROVIDERS.md`** — per provider a "Usage limit" part: which data is read, what counts as reached, where the reset time comes from. Codex: verified from the application's event log on 2026-12-26 (window data, message text, order of notifications, `rateLimitReachedType` stays null, the `premium` bucket without windows); not verified: `codexErrorInfo` of the limit error, the message form for the weekly window; state that the `error`/`turn/completed` lines of `tests/fixtures/codex_usage_limit.jsonl` are constructed. Claude Code: `rate_limit_event` recorded with `allowed` only; `rejected` and the error texts are `NotVerified`.
- [ ] **Step 2: `docs/ARCHITECTURE.md`** — fallback chain on the agent, `ProviderLimitTracker`, entry selection, the automatic restart as the one exception to "retry is never automatic" and to the recovery decision for write tasks, follow-up rule, scope (worker tasks only).
- [ ] **Step 3: `docs/MCP_TOOLS.md`** — if `attempts` is described, say that attempts cut off by a usage limit are not counted.
- [ ] **Step 4: Run the full test suite one last time, expect PASS**
- [ ] **Step 5: Commit** — `Document provider fallback and usage limit detection`
