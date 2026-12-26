# Provider fallback for worker tasks — design

Date: 2026-12-26
Status: awaiting approval

## Intent

When a provider's usage limit is reached, worker tasks must keep running on another provider instead of failing and leaving the workflow stuck. Each agent gets an ordered fallback chain of arbitrary length. The chain is built so that more providers can be added later without touching the fallback logic.

## Goals

- An agent has a primary provider entry plus any number of ordered fallback entries. Each entry carries its own provider, model and effort (model and effort values are provider-specific).
- "Usage limit reached" is detected per provider from structured provider output, including the time the limit resets.
- A provider at its limit is blocked for all agents until the reset time. New tasks go directly to the first usable entry of their agent's chain.
- A task whose turn is ended by a usage limit is restarted automatically on the next usable entry. No user decision is required, also for write tasks.
- When every entry of the chain is blocked, the task waits in the queue and starts by itself when a provider becomes free. It does not fail.
- Every switch is visible: in the attempt history, in the task row, and as a notification.

## Non-goals

- Coordinator and chat sessions. They keep using the primary entry only and behave as today when the limit is hit. (Decided by the user: workers first.)
- Fallback on other errors (authentication, missing executable, model unavailable, crashes, timeouts). Only the usage limit triggers a switch. The trigger sits in one place so other kinds can be added later.
- Carrying conversation context from one provider to another. A restarted task starts a fresh provider session. (Follow-ups get the source task's instructions and result as text, see below.)
- Predictive switching before the limit is reached (for example at 95 % utilization).
- Default fallback chains in the built-in team templates. They stay empty; the user configures chains.

## Anti-goals

- Silent switching. A task must never run on another provider without the attempt history and the task row saying so.
- Restart loops that burn attempts while a provider stays at its limit.
- Running a task on a fallback provider that cannot enforce the agent's permission policy. Fail-closed behaviour stays.
- Treating transient errors (HTTP 429 bursts, "overloaded", errors the provider retries itself) as a usage limit.

## Constraints found in the code

- `AgentDefinition` (`src/AgentWorkspace.Core/Domain/Models.cs`) has exactly one `ProviderId`, `Model`, `Effort`. The `agents` table mirrors that.
- `ProviderErrorKind` (`Core/Providers/Contracts.cs`) has no limit kind. Limit errors currently classify as `Other` and the task becomes `Failed`.
- Both providers report limits in structured form. Seen in `tests/fixtures`:
  - Claude Code: a `rate_limit_info` object with `status` (`"allowed"` in all recordings), `resetsAt` (epoch seconds), `rateLimitType`, and per-window data.
  - Codex: notification `account/rateLimits/updated` with `rateLimitReachedType` (`null` in all recordings) and `primary`/`secondary` windows with `usedPercent` and `resetsAt`.
  - No recording shows a limit that was actually reached. The structured "reached" shapes are not verified; for Codex the message text is known (see Limit detection).
- `TaskStateMachine` has no transition from an active state back to `Queued`. Retry is documented as "never automatic", and an interrupted write task requires a user recovery decision (`TaskScheduler.RetryAsync`).
- `TaskScheduler.DispatchQueuedAsync` counts per-provider slots with `agent.ProviderId` and publishes a wait reason per queued task (`QueueWait`).
- A task keeps one worker session (`TaskRecord.WorkerSessionId`), and a session record is bound to one provider (`AgentSessionRecord.ProviderId`, `ProviderSessionId`). Follow-up tasks reuse the source task's session.
- `SaveResultAsync` creates a delivery to the coordinator for every saved result.
- The write-task result takes observed changed files from a Git snapshot taken at the start of the attempt.
- Codex is `McpClient = NotVerified`, so it is not usable as coordinator. Irrelevant for this scope, relevant when coordinators are added later.

## Approaches

**A. Chain on the agent, selection in the scheduler (chosen).** The agent carries the fallback list. A central tracker records until when each provider is blocked. The scheduler picks the first usable entry at dispatch; a task hit by the limit returns to the queue and the next dispatch pass starts it on the next entry. Existing rules keep working unchanged: per-provider slots, writer overlap, wait reasons. Cost: touches scheduler, agent model, database, agent editor.

**B. A composite provider that switches internally.** One `IAgentProvider` wrapping several others. The scheduler stays almost untouched, but slot counting becomes wrong, attempts and sessions no longer show the real provider, and per-entry model, effort and policy checks do not fit `IAgentProvider`. It hides exactly what must be visible.

**C. Fallback as a reference to another agent.** No new entry format, but role prompt and permissions must be maintained twice per fallback, fallback agents show up in teams and pickers, and chains can form cycles.

The user picked A.

## Design

### Agent model

- `AgentDefinition` gets `Fallbacks`: an ordered list of entries `{ ProviderId, Model, Effort }`. The existing `ProviderId`/`Model`/`Effort` remain the primary entry.
- An empty list is a chain of one. Everything below applies to it as well (decided by the user): a task of an agent without fallbacks waits for the reset time instead of failing, and a task cut off by the limit is requeued and restarted on the same provider once its block has expired.
- Persisted as a new JSON column on `agents` through a new migration. Existing rows get an empty list.
- Project overrides carry the list like every other agent field.
- The same provider may appear more than once in a chain (for example with a cheaper model). Since the block is per provider, such an entry is only useful for future non-limit triggers; the editor allows it without special handling.

### Limit detection

- New normalized event carrying the provider's limit status: reached or not, reset time if reported, the limit window name if reported, raw JSON. Both mappers emit it from the structured data named above.
- New `ProviderErrorKind.UsageLimit`. A turn or session start that fails because of the usage limit reports this kind, both as `ProviderError` event and as `ProviderException`.
- The mappers decide "reached" from structured fields first (`status` for Claude Code, exhausted windows for Codex as described below). Matching on error text is allowed only as a second line for the failing-turn case, and must be narrow enough not to catch transient 429/overloaded errors or errors Codex marks as "will retry".
- Codex, confirmed by the user (2026-12-26): a reached limit surfaces as this message text, and Codex usually reaches its limit before Claude Code does:

  `You’ve hit your usage limit. Upgrade to Pro (https://chatgpt.com/explore/pro), visit https://chatgpt.com/settings/usage to purchase more credits or try again at 10:34 PM.`

  - The apostrophe is typographic (`’`); matching must accept `'` as well.
  - Match on the stable part ("hit your usage limit"); the upgrade/credits wording depends on the plan and must not be part of the match.
  - The reset time in the text is a local time of day without a date. Prefer `resetsAt` from `account/rateLimits/updated` (see the observations below). Parse the text only if no structured reset time is available: the next occurrence of that local time. Whether the text carries a date for the weekly window is not verified; if the time cannot be parsed, use the default cooldown.
  - Observed in the application's own event log for two real limit hits on 2026-12-26 (20:44:55Z and 21:04:51Z), in this order: `account/rateLimits/updated` → `thread/status/changed` with `status.type = "systemError"` → `ProviderError` (kind `Other`) with the text above → `TurnCompleted` failed with the same text.
  - `rateLimitReachedType` was `null` in every update, also at the limit. It cannot be the signal.
  - The signal is the window data of the bucket `limitId = "codex"`: `primary.usedPercent = 100` with `resetsAt = 1798320846`, which is 22:34:06 local time and matches "try again at 10:34 PM". Rule: a window with `usedPercent >= 100` means reached, and its `resetsAt` is the reset time; with several exhausted windows the latest `resetsAt` counts.
  - Right before the failure a second bucket arrives (`limitId = "premium"`, `primary` and `secondary` both `null`). An update whose windows are `null` carries no information and must neither set nor clear a block. Limit state is evaluated per `limitId`.
  - The first exhausted update arrived 52 seconds before the turn failed, and a task dispatched 20 minutes later failed at once on the same limit. Blocking the provider on the status event prevents that second failure; the running turn is still only ended by the error, not by the status event.
  - The first cut-off turn had already changed files (a `turn/diff/updated` followed the failure), so partial changes after a limit are real, not theoretical.
  - The raw `error` notification is not stored, so its `codexErrorInfo` value is not verified. Classification must work from the message text and may additionally use `codexErrorInfo` once its value is established.
- Claude Code: no "reached" output is available yet.
- For everything not confirmed above, the builder must first establish the actual shapes (provider documentation, CLI source/strings, or a real capture if an account is at its limit). Whatever cannot be confirmed is marked `NotVerified` in `docs/PROVIDERS.md`, in line with how the project documents provider behaviour. Tests use fixtures in the established `tests/fixtures` format.

### Provider limit tracker

- One component in Orchestration holds, per provider ID, "blocked until".
- It is fed by `LiveSessionManager` from the limit status event and from `UsageLimit` errors, for every session kind (a coordinator session hitting the limit also blocks the provider for worker dispatch).
- Reset time unknown: block for a default cooldown (my call: 15 minutes, a value in `OrchestrationOptions`, no UI).
- Reset time in the past or absurdly far ahead (more than 8 days): treat as unknown.
- A later status event saying "not reached" for that provider clears the block.
- In memory only (my call). After an app restart the first task may hit the limit once more; that attempt ends immediately and re-establishes the block.
- When a block expires the scheduler must wake up by itself, so waiting tasks start without another trigger.
- The block state is observable for the UI.

### Entry selection at dispatch

For a queued task the scheduler walks primary entry, then fallbacks in order, and takes the first entry that is usable:

- the provider is registered,
- the provider is not blocked,
- the provider can enforce the agent's permission policy (`DescribeEffectivePolicy` has no unenforceable items).

Then:

- The chosen entry's provider is the one used for the per-provider slot check and for `Running.ProviderId`. If that provider has no free slot the task waits for the slot; it does not skip to a later entry (a full slot is not a limit).
- The session is started with the agent definition whose provider, model and effort are replaced by the chosen entry. Model and effort are resolved against that provider by the existing `ModelResolver`.
- If an entry is skipped because the policy is unenforceable or the provider is unknown, that is logged and shown in the agent editor validation; it is not an error at run time as long as another entry is usable.
- If no entry is usable and at least one is merely blocked: the task stays `Queued` with a wait reason naming the earliest reset time, for example "All providers at usage limit" / "claude until 14:30, codex until 16:05".
- If no entry is usable and none is blocked (all unknown or unenforceable): the task fails as today, with the reason of the primary entry.
- The primary entry is always preferred again once its block has expired. There is no stickiness to a fallback.

### Worker sessions across providers

- A session record stays bound to one provider. If the task's existing worker session belongs to a different provider than the chosen entry, a new session record is created for the chosen provider and becomes the task's `WorkerSessionId`. The old session stays in the database and remains readable.
- A task restarted after a limit always gets a fresh session record and a fresh provider session, also when it lands on the same provider again. It never resumes the cut-off conversation (author's call).

### Follow-up tasks

A follow-up (`send_agent_message`, `FollowUpAsync`) carries only the message and depends on the context of the source task's session. Decided by the user:

- Entry selection for a follow-up first tries the provider of the existing worker session, whatever its position in the chain. While that provider is usable, the follow-up runs there and resumes the session as today. This is the one exception to "no stickiness".
- If that provider is blocked (or otherwise unusable), normal entry selection applies, a fresh session is started, and the prompt additionally contains the source task's instructions and its latest result, so the new provider has the context the message refers to.
- If the session's provider no longer appears in the agent's chain but is usable, it is still preferred (author's call): the session exists and holds the context.

### Limit hit during a running task

- If the turn (or the session start) of a task ends with `UsageLimit`:
  - the provider is blocked in the tracker,
  - the attempt is closed as failed with an error that names the provider and the limit, for example "usage limit reached on claude (resets 14:30)",
  - the live session is closed,
  - the task goes back to `Queued` with a state reason saying it was restarted because of the limit,
  - no result is delivered to the coordinator and `TaskFinished` is not raised: the task is not finished.
- `TaskStateMachine` gains the transition from the active states (`Running`, `WaitingForApproval`, `WaitingForInput`) to `Queued`. It is used only by this path.
- The next dispatch pass picks the next usable entry as described above. The new attempt's prompt gets a note that a previous attempt was cut off by a provider limit and may have left partial changes, so the current state of the files must be inspected first. Same wording idea as the existing recovery retry.
- This is a deliberate exception to "retry is never automatic" and to the recovery decision for interrupted write tasks. It applies only to the usage-limit case. User interrupts, timeouts and crashes behave as today. `docs/ARCHITECTURE.md` and the comment on `RetryAsync` are updated to say so.
- Pending approvals of the cut-off session are resolved the same way as when a session is closed today.
- Changed files: the final result of the task must list files changed by cut-off attempts as well, not only those of the last attempt. How (keeping the first snapshot, or storing per-attempt observations) is left to the builder.
- Attempt budget (decided by the user): attempts cut off by a limit do not count against the workflow's `MaxAttemptsPerTask`. They are counted separately and persisted, with a limit of 5 automatic limit restarts per task; after that the task fails with a reason that says so. The budget check in `RetryAsync` and the `attempts` value given to the coordinator use the count without limit-cut attempts. In the attempt history these attempts stay visible and are marked as cut off by a limit.
- Timeouts (`TaskTimeoutMinutes`) apply per attempt as today.

### What the user sees

Agent editor (Settings): below provider / model / effort, a "Fallbacks" list.

```
Provider   [claude ▾]   Model [opus ▾]    Effort [high ▾]
Fallbacks  (used for worker tasks when a provider is at its usage limit)
  1. [codex ▾]    Model [(default) ▾]   Effort [high ▾]    ↑ ↓ ✕
  2. [gemini ▾]   Model [pro ▾]         Effort [(default) ▾] ↑ ↓ ✕
  [+ Add fallback]
```

- Each row offers the models and efforts the chosen provider reports, exactly like the primary row.
- Validation shows per entry what is shown for the primary today (unknown provider, unsupported model/effort, unenforceable policy). An unusable fallback is a warning, not a save blocker.
- For coordinator agents the list is shown with a hint that fallbacks currently apply to worker tasks only.

Task monitor:

- Wait reason when all entries are blocked (see above).
- A running or finished task that is not on its primary entry shows the provider actually used.
- Attempt history shows provider and model per attempt and the limit error of cut-off attempts.

Notifications:

- Warning when a provider becomes blocked: provider, reset time.
- Warning when a task is restarted on another provider: task, from, to.

Provider information (Settings): shows "at usage limit until HH:mm" for a blocked provider.

### Documentation

- `docs/PROVIDERS.md`: limit reporting per provider, verified vs. not verified.
- `docs/ARCHITECTURE.md`: fallback chain, tracker, the automatic-restart exception.

### Tests

Deterministic tests with the existing `MockProvider` / `TestHost` setup cover at least:

- entry selection: primary free; primary blocked; several blocked; unenforceable entry skipped; all blocked → waits with reason and starts after expiry,
- limit during a turn → task requeued, new attempt on next entry, old attempt failed with limit error, no delivery, no `TaskFinished` until the real end,
- write task restarted without a recovery decision; user interrupt of a write task still requires one,
- slot accounting uses the chosen provider,
- loop guard; limit-cut attempts not counted against `MaxAttemptsPerTask`,
- agent without fallbacks: waits while blocked, restarts on the same provider with a fresh session,
- follow-up: stays on the session's provider while usable; on a blocked provider gets a fresh session with source instructions and result in the prompt,
- mapper tests for both providers: status event and `UsageLimit` classification, transient errors not classified as limit,
- persistence round trip of the fallback list including migration of existing rows.

## Left to the builder

- Names and exact shapes of the new types, column and migration.
- How the scheduler is woken at block expiry.
- How changed files of cut-off attempts reach the final result.
- Whether the attempt record stores provider/model directly or derives it from its session.
- Layout details of the fallback rows in the existing settings window.

## Calls made by the author (not decided by the user)

- 15-minute default cooldown when no reset time is known; no UI for it.
- Block state kept in memory only.
- A restart after a limit always uses a fresh session, also on the same provider.
- A follow-up prefers its session's provider even if that provider was removed from the chain.
- A full provider slot does not cause a skip to the next entry.
- No stickiness: the primary entry is used again as soon as its block expires.
- Built-in team templates get no default fallbacks.
- Limit status from any session kind (including coordinator and chat) blocks the provider for worker dispatch.
