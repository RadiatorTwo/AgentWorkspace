# OpenCode Provider and Custom Endpoints Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** Add OpenCode as a third agent CLI and let the user add OpenAI-compatible endpoints in Settings, each appearing as its own provider that runs through OpenCode.

**Architecture:** A new adapter project `AgentWorkspace.Providers.OpenCode` drives `opencode acp` (Agent Client Protocol, newline-delimited JSON-RPC over stdio), one process per session. Each process gets a generated config file via `OPENCODE_CONFIG` that forces permission prompts and declares the session's custom endpoint; the API key travels only in the process environment. The provider registry becomes changeable so endpoints saved in Settings appear as providers at once, and an unreachable endpoint blocks its provider for a short time so the existing fallback chain applies.

**Tech Stack:** .NET (see `global.json`), C#, Avalonia, CommunityToolkit.Mvvm, xUnit, System.Text.Json, `System.Security.Cryptography.ProtectedData` (new package), OpenCode 2.6.7.

**Spec:** `docs/superpowers/specs/2026-12-27-opencode-provider-design.md`. Read it before any task; it holds the observed protocol shapes and what is not verified.

## Global Constraints

- Branch `opencode-provider`, created from `provider-fallback`. Do not commit to `provider-fallback` or `main`.
- No `Co-Authored-By` or any AI attribution in commit messages. Check `git log -1 --format=%B` after each commit.
- An API key never appears in process arguments, the generated config file, logs, events or the Settings UI. Every decrypted key is registered with `SecretRedactor` before a process starts.
- The user's own OpenCode files (`~/.config/opencode`, project `opencode.json`) are never written.
- `XDG_CONFIG_HOME` and `OPENCODE_CONFIG_DIR` are not set for child processes.
- A capability is `Support.Supported` only after it ran against the real `opencode` binary in Task 9. Until then `NotVerified`. `OsSandbox` is `Unsupported`.
- Provider IDs: built-in `opencode`; custom endpoints `custom_<slug>`.
- Follow the existing adapters' style (file split, primary constructors, dense single-file classes). Tests go in `tests/AgentWorkspace.Tests`, fixtures in `tests/fixtures`.
- Build: `dotnet build AgentWorkspace.sln`. Tests: `dotnet test tests/AgentWorkspace.Tests`. Both must be clean before each commit.

## Review Focus

1. Endpoint names that give an empty or duplicate slug (`"!!!"`, two endpoints named `Magnitude`): each endpoint still gets a unique, non-empty ID. Test in Task 3.
2. Model IDs containing `/` or `:` (`qwen3.5:9b-32k`, `org/model`): only the leading `custom_<slug>/` is stripped and re-added. Test in Task 6.
3. A stored key that cannot be decrypted (other Windows user, corrupted base64): the endpoint reports "key unreadable, enter it again" and nothing throws. Test in Task 3 and Task 7.
4. `opencode` exits during a turn or while an approval is pending: the turn ends as failed, pending approvals are cancelled. Test in Task 6.
5. An endpoint is removed while agents reference it: saving succeeds, those agents are skipped with "Unknown provider", a running session keeps running. Test in Task 7.

## File Structure

| File | Responsibility |
|---|---|
| `src/AgentWorkspace.Core/Providers/Contracts.cs` | add `ProviderErrorKind.Unreachable` |
| `src/AgentWorkspace.Core/Abstractions/Services.cs` | changeable `ProviderRegistry` |
| `src/AgentWorkspace.Orchestration/ProviderLimitTracker.cs`, `LiveSessionManager.cs`, `TaskScheduler.cs`, `OrchestrationEvents.cs` | unreachable blocks and fallback |
| `src/AgentWorkspace.Providers.OpenCode/OpenCodeConfig.cs` | generated config JSON, key variable names |
| `src/AgentWorkspace.Providers.OpenCode/OpenCodePolicy.cs` | effective policy, request classification, policy deny entries |
| `src/AgentWorkspace.Providers.OpenCode/AcpRpc.cs` | JSON-RPC client that keeps error `code` and `data` |
| `src/AgentWorkspace.Providers.OpenCode/OpenCodeEventMapper.cs` | `session/update` and errors to `AgentEvent`s |
| `src/AgentWorkspace.Providers.OpenCode/OpenCodeSession.cs` | one process, one session, turns, approvals |
| `src/AgentWorkspace.Providers.OpenCode/OpenCodeProvider.cs` | status, models, session start |
| `src/AgentWorkspace.Desktop/Services/SecretProtector.cs` | DPAPI wrapper |
| `src/AgentWorkspace.Desktop/Services/SettingsService.cs` | `OpenCodePath`, `CustomEndpoints`, building providers |
| `src/AgentWorkspace.Desktop/ViewModels/SettingsViewModel.cs`, `Views/SettingsWindow.axaml` | endpoint editor |
| `tests/AgentWorkspace.Tests/OpenCodeAdapterTests.cs`, `OpenCodePolicyTests.cs`, `CustomEndpointTests.cs` | new tests |
| `tests/fixtures/opencode_*.jsonl` | ACP fixtures |
| `docs/PROVIDERS.md`, `docs/ARCHITECTURE.md` | documentation |

---

### Task 1: Unreachable providers fall back

**Files:**
- Modify: `src/AgentWorkspace.Core/Providers/Contracts.cs` (enum), `src/AgentWorkspace.Orchestration/OrchestrationEvents.cs` (options), `ProviderLimitTracker.cs`, `LiveSessionManager.cs:77-81,136-140`, `TaskScheduler.cs:311,325-330,357-371`, `src/AgentWorkspace.Desktop/ViewModels/SettingsViewModel.cs:244` and the task monitor text in `PanelViewModels.cs:195`
- Test: `tests/AgentWorkspace.Tests/ProviderLimitTrackerTests.cs`, `FallbackSchedulerTests.cs`

**Interfaces:**
- Produces:
  - `ProviderErrorKind.Unreachable` (appended last, after `UsageLimit`)
  - `OrchestrationOptions.UnreachableCooldown` (`TimeSpan`, default 5 minutes)
  - `enum ProviderBlockKind { UsageLimit, Unreachable }`
  - `void ProviderLimitTracker.ReportUnreachable(string providerId)`: blocks for `UnreachableCooldown` under its own scope `"unreachable"`, only if the provider is free
  - `ProviderBlockKind? ProviderLimitTracker.BlockKind(string providerId)`: kind of the block that ends last; null when free
  - a successful turn on a provider clears its `"unreachable"` scope: `void ProviderLimitTracker.ReportReachable(string providerId)`

- [ ] **Step 1: Write the failing tracker tests** in `ProviderLimitTrackerTests.cs`, using the file's existing clock and sink helpers:

```csharp
[Fact] public void Unreachable_blocks_for_the_unreachable_cooldown()
// ReportUnreachable("custom_x") at T0 with UnreachableCooldown = 5 min:
// BlockedUntil("custom_x") == T0 + 5 min; BlockKind("custom_x") == ProviderBlockKind.Unreachable;
// one Warning notification whose title is "custom_x: endpoint unreachable".

[Fact] public void Unreachable_does_not_shorten_a_usage_limit()
// Report(UsageLimitStatus reached, ResetsAt = T0 + 2 h), then ReportUnreachable:
// BlockedUntil == T0 + 2 h; BlockKind == ProviderBlockKind.UsageLimit.

[Fact] public void Reachable_clears_only_the_unreachable_block()
// ReportUnreachable, then ReportReachable: BlockedUntil == null, Changed raised.
// With a usage limit also set: ReportReachable leaves BlockedUntil at the limit's reset.
```

- [ ] **Step 2: Run** `dotnet test tests/AgentWorkspace.Tests --filter ProviderLimitTrackerTests`. Expected: the three new tests fail to compile.
- [ ] **Step 3: Implement** the enum member, the option and the three tracker members. `SetBlock` gains a notification title parameter so an unreachable block does not say "usage limit reached".
- [ ] **Step 4: Run** the filter again. Expected: PASS.
- [ ] **Step 5: Write the failing scheduler test** in `FallbackSchedulerTests.cs`, modelled on the existing usage-limit fallback test:

```csharp
[Fact] public async Task Unreachable_primary_moves_the_task_to_its_fallback()
// Agent: primary "a", fallback "b". MockProvider "a" yields ProviderError(Unreachable, "ECONNREFUSED") + TurnCompleted(Failed).
// Expect: the task completes on "b"; limits.BlockKind("a") == Unreachable; the first attempt is marked LimitCut;
// no Error notification titled "...: Unreachable" (the tracker's warning covers it).

[Fact] public async Task Unreachable_without_a_fallback_fails_after_the_cooldown_restarts()
// Agent with no fallback, provider always unreachable: the task ends Failed with a reason containing
// "unreachable on a" and "automatic restarts"; never more than MaxUsageLimitRestarts restarts.
```

- [ ] **Step 6: Run** the filter `FallbackSchedulerTests`. Expected: FAIL.
- [ ] **Step 7: Implement.** `LiveSessionManager`: `ProviderError` or `ProviderException` of kind `Unreachable` calls `limits.ReportUnreachable`; a `TurnCompleted(Completed)` calls `limits.ReportReachable`. `TaskScheduler`: every place that tests `ProviderErrorKind.UsageLimit` also accepts `Unreachable` (one private helper `IsBlockingKind`), and the give-up reason reads `"{provider} unreachable; gave up after N automatic restarts"` for that kind. UI texts: `"Unreachable until HH:mm"` in the provider info and `"cut off: provider unreachable"` in the task monitor when the block kind says so.
- [ ] **Step 8: Run** `dotnet test tests/AgentWorkspace.Tests`. Expected: all pass.
- [ ] **Step 9: Commit** `Fall back when a provider is unreachable`.

---

### Task 2: Changeable provider registry

**Files:**
- Modify: `src/AgentWorkspace.Core/Abstractions/Services.cs:11-21`, `src/AgentWorkspace.Orchestration/ServiceRegistration.cs:30`
- Test: `tests/AgentWorkspace.Tests/CoreTests.cs`

**Interfaces:**
- Produces:
  - `IProviderRegistry.Changed` (`event Action?`)
  - `void ProviderRegistry.SetDynamic(IReadOnlyList<IAgentProvider> providers)`: replaces the dynamic set; `All` is the fixed providers followed by the dynamic ones; a dynamic provider whose ID equals a fixed one is dropped; raises `Changed` once
  - `ProviderRegistry` registered as a singleton by its concrete type, with `IProviderRegistry` resolving to the same instance

- [ ] **Step 1: Write the failing test**

```csharp
[Fact] public void Registry_swaps_dynamic_providers()
// fixed: [mock "a"]; SetDynamic([mock "custom_x", mock "A"]):
// All ids == ["a", "custom_x"]; Find("CUSTOM_X") != null; Changed raised exactly once.
// SetDynamic([]): All ids == ["a"]; Find("custom_x") == null.
```

- [ ] **Step 2: Run** `dotnet test tests/AgentWorkspace.Tests --filter Registry_swaps`. Expected: FAIL (no `SetDynamic`).
- [ ] **Step 3: Implement.** `All` returns an immutable snapshot swapped atomically, so readers on other threads never see a half-built list.
- [ ] **Step 4: Run.** Expected: PASS, and the full suite still passes.
- [ ] **Step 5: Commit** `Let the provider registry take providers at runtime`.

---

### Task 3: Custom endpoint settings and key protection

**Files:**
- Create: `src/AgentWorkspace.Desktop/Services/SecretProtector.cs`
- Modify: `src/AgentWorkspace.Desktop/Services/SettingsService.cs` (`AppSettings`, `Sanitize`), `AgentWorkspace.Desktop.csproj` (package `System.Security.Cryptography.ProtectedData`, version matching the other Microsoft packages)
- Test: `tests/AgentWorkspace.Tests/CustomEndpointTests.cs`

**Interfaces:**
- Produces:
  - `interface ISecretProtector { string Protect(string plain); string? Unprotect(string stored); bool IsSupported { get; } }`
  - `sealed class DpapiSecretProtector : ISecretProtector`: `ProtectedData`, `DataProtectionScope.CurrentUser`, base64. `Unprotect` returns null on any failure. On a non-Windows OS `IsSupported` is false and `Protect` throws `PlatformNotSupportedException`.
  - `sealed record CustomEndpointSettings { string Id; string Name; string BaseUrl; string ProtectedApiKey = ""; IReadOnlyList<string> Models = []; bool Enabled = true; }`
  - `AppSettings.OpenCodePath` (default `"opencode"`), `AppSettings.CustomEndpoints` (`IReadOnlyList<CustomEndpointSettings>`, default empty)
  - `static string SettingsService.EndpointId(string name, IEnumerable<string> taken)`: `custom_` + lower-case name with every run of non `[a-z0-9]` replaced by `_`, trimmed of `_`; `custom_endpoint` when that is empty; `_2`, `_3`… appended while taken
  - `static string? SettingsService.BaseUrlProblem(string url)`: null when the URL is absolute `http`/`https`; otherwise the message shown in the editor

- [ ] **Step 1: Write the failing tests**

```csharp
[Theory]
[InlineData("Magnitude", "custom_magnitude")]
[InlineData("My LAN box #2", "custom_my_lan_box_2")]
[InlineData("!!!", "custom_endpoint")]
public void Endpoint_id_from_name(string name, string id) => Assert.Equal(id, SettingsService.EndpointId(name, []));

[Fact] public void Endpoint_id_is_unique()
    => Assert.Equal("custom_magnitude_2", SettingsService.EndpointId("Magnitude", ["custom_magnitude"]));

[Theory]
[InlineData("http://192.168.1.107:10100/inference/v1", true)]
[InlineData("https://x.example/v1/", true)]
[InlineData("192.168.1.107:10100/v1", false)]
[InlineData("ftp://x/v1", false)]
[InlineData("", false)]
public void Base_url_validation(string url, bool ok) => Assert.Equal(ok, SettingsService.BaseUrlProblem(url) == null);

[Fact] public void Sanitize_cleans_endpoints()
// input: name " Magnitude ", url "http://h/v1/", models [" a ", "", "a", "b"], OpenCodePath "  "
// output: Name "Magnitude", BaseUrl "http://h/v1", Models ["a","b"], OpenCodePath "opencode";
// an entry with an invalid URL or blank name is dropped; duplicate Ids keep the first.

[Fact] public void Dpapi_round_trip_and_failure()   // skipped unless OperatingSystem.IsWindows()
// Unprotect(Protect("sekret-123")) == "sekret-123"; Protect output does not contain "sekret";
// Unprotect("not base64!") == null; Unprotect(Convert.ToBase64String([1,2,3])) == null.

[Fact] public async Task Settings_json_holds_no_plain_key()
// Save settings with an endpoint whose ProtectedApiKey = protector.Protect("sekret-123");
// the JSON written to ISettingsStore does not contain "sekret-123".
```

- [ ] **Step 2: Run** `dotnet test tests/AgentWorkspace.Tests --filter CustomEndpointTests`. Expected: compile failure.
- [ ] **Step 3: Implement** the protector, the record, the two settings fields and the `Sanitize` additions. Change the class comment on `SettingsService` to say that only custom endpoint keys are stored, DPAPI-encrypted.
- [ ] **Step 4: Run.** Expected: PASS.
- [ ] **Step 5: Commit** `Store custom endpoints and their keys in the settings`.

---

### Task 4: OpenCode project, generated config and policy

**Files:**
- Create: `src/AgentWorkspace.Providers.OpenCode/AgentWorkspace.Providers.OpenCode.csproj` (copy of the Codex csproj), `OpenCodeConfig.cs`, `OpenCodePolicy.cs`
- Modify: `AgentWorkspace.sln`, `tests/AgentWorkspace.Tests/AgentWorkspace.Tests.csproj` and `src/AgentWorkspace.Desktop/AgentWorkspace.Desktop.csproj` (project references)
- Test: `tests/AgentWorkspace.Tests/OpenCodePolicyTests.cs`

**Interfaces:**
- Produces:
  - `sealed record OpenCodeEndpoint(string Id, string Name, string BaseUrl, string ApiKey, IReadOnlyList<string> Models)`
  - `static string OpenCodeConfig.KeyVariable(string endpointId)`: `"AGENTWORKSPACE_KEY_"` + the ID upper-cased with every non `[A-Z0-9]` character as `_`
  - `static JsonObject OpenCodeConfig.Build(OpenCodeEndpoint? endpoint, PermissionPolicy? policy)`: `endpoint` null for the built-in provider; `policy` null for status and model listing
  - `static EffectivePolicy OpenCodePolicy.Describe(PermissionPolicy p)`
  - `sealed record OpenCodePolicy.Decision(PermissionCategory Category, PermissionLevel Level, string Reason) { string GrantKey }` (same shape as `CodexPolicy.Decision`)
  - `static Decision OpenCodePolicy.Classify(PermissionPolicy p, string kind, string toolName, string command, IReadOnlyList<string> paths, IReadOnlyList<string> sessionDirectories, string? orchestratorMcpName)`
  - `static IReadOnlyList<string> OpenCodePolicy.DeniedResources(PermissionPolicy p)`

Config shape (`Build`):

```jsonc
{
  "agents": { "build": { "permissions": [ { "action": "*", "resource": "*", "effect": "ask" } ] } },   // only when policy != null
  "policies": [ { "action": "tool.use", "resource": "<each DeniedResources entry>", "effect": "deny" } ], // only when non-empty
  "providers": { "<endpoint.Id>": {                                                                      // only when endpoint != null
      "name": "<Name>", "env": ["<KeyVariable(Id)>"],
      "package": "@opencode/ai/providers/openai-compatible",
      "settings": { "baseURL": "<BaseUrl>" },
      "discovery": { "format": "openai" },
      "models": { "<id>": { "name": "<id>" } }                                                           // only when Models is non-empty
  } }
}
```

`DeniedResources`: Read=Deny → `read:*`, `glob:*`, `grep:*`; Write=Deny → `edit:*`; Commands=Deny → `shell:*`; Network=Deny → `webfetch:*`, `websearch:*`; GitPush=Deny (Commands not Deny) → `shell:git push *`; GitCommit=Deny (Commands not Deny) → `shell:git commit *`.

`Classify`, first match wins:

| Input | Category | Level |
|---|---|---|
| `toolName` starts with `orchestratorMcpName + "_"` | Delegation | `p.Delegation` |
| `kind` `execute`, command matches the git push pattern of `CodexPolicy` | GitPush | `Min(p.Commands, p.GitPush)` |
| `kind` `execute`, command matches the git commit pattern of `CodexPolicy` | GitCommit | `Min(p.Commands, p.GitCommit)` |
| `kind` `execute` | Commands | `p.Commands` |
| any path outside every `sessionDirectories` entry (case-insensitive, `/` and `\` equal) | ExternalDirectories | `Min(level the kind would get, p.ExternalDirectories)` |
| `kind` `read` or `search` | Read | `p.Read` |
| `kind` `edit`, `delete` or `move` | Write | `p.Write` |
| `kind` `fetch`, or `toolName` `websearch` | Network | `p.Network` |
| anything else | Commands | `Deny`, reason `"unrecognised tool <toolName>"` |

`Describe`: a category requested as Deny → `Enforced`, mechanism "OpenCode policy entry denies the tool; the host also rejects the request."; otherwise `ApprovalGated`, mechanism "OpenCode asks the host before every action; the host answers from this policy. A project opencode.json that redefines the build agent's permissions may weaken this." GitCommit and GitPush are `Advisory` ("pattern match on the command") unless Commands is Deny. Nothing is `Unenforceable`.

- [ ] **Step 1: Write the failing tests**

```csharp
[Fact] public void Key_variable_name() => Assert.Equal("AGENTWORKSPACE_KEY_CUSTOM_MY_BOX", OpenCodeConfig.KeyVariable("custom_my-box"));

[Fact] public void Config_never_contains_the_key()
// Build(new("custom_m","Magnitude","http://h/v1","sekret-123",["a"]), PermissionPolicy.Writer).ToJsonString()
// does not contain "sekret-123"; providers.custom_m.env[0] == "AGENTWORKSPACE_KEY_CUSTOM_M";
// settings.baseURL == "http://h/v1"; discovery.format == "openai"; models has key "a".

[Fact] public void Config_forces_ask_and_denies_what_the_policy_denies()
// Build(null, PermissionPolicy.ReadOnly): agents.build.permissions == [{action:"*",resource:"*",effect:"ask"}];
// policies resources == ["edit:*","shell:*","webfetch:*","websearch:*"]; no "providers" member.
// Build(null, null): no "agents", no "policies".

[Theory]
[InlineData("execute", "shell", "git push origin x", PermissionCategory.GitPush, PermissionLevel.Deny)]      // Writer
[InlineData("execute", "shell", "dotnet test", PermissionCategory.Commands, PermissionLevel.Ask)]
[InlineData("edit", "write", "", PermissionCategory.Write, PermissionLevel.Allow)]
[InlineData("read", "read", "", PermissionCategory.Read, PermissionLevel.Allow)]
[InlineData("fetch", "webfetch", "", PermissionCategory.Network, PermissionLevel.Deny)]
[InlineData("other", "fastsh_run", "", PermissionCategory.Commands, PermissionLevel.Deny)]
public void Classify_under_the_writer_policy(string kind, string tool, string command, PermissionCategory c, PermissionLevel l)
// paths: [@"C:\work\a.txt"], sessionDirectories: [@"C:\work"], orchestratorMcpName: "orchestrator"

[Fact] public void Classify_external_path_and_delegation()
// kind "edit", path @"C:\other\a.txt", dirs [@"C:\work"], Writer → ExternalDirectories, Ask.
// kind "read", path "c:/WORK/sub/a.txt" → Read, Allow (inside, despite case and slashes).
// tool "orchestrator_create_task" under PermissionPolicy.Coordinator → Delegation, Allow.

[Fact] public void Describe_has_no_unenforceable_item()
// For ReadOnly, Writer, Verifier, Coordinator: Describe(p).Unenforceable is empty;
// Write under ReadOnly is Enforced; Write under Writer is ApprovalGated.
```

- [ ] **Step 2: Run** `dotnet test tests/AgentWorkspace.Tests --filter OpenCodePolicyTests`. Expected: compile failure.
- [ ] **Step 3: Implement** the project, `OpenCodeConfig` and `OpenCodePolicy`. Reuse the two git regexes by making them accessible from `CodexPolicy` or by moving them to Core; do not copy them.
- [ ] **Step 4: Run.** Expected: PASS.
- [ ] **Step 5: Commit** `Add the OpenCode config generator and permission policy`.

---

### Task 5: ACP client and event mapping

**Files:**
- Create: `src/AgentWorkspace.Providers.OpenCode/AcpRpc.cs`, `OpenCodeEventMapper.cs`, `tests/fixtures/opencode_chat.jsonl`, `opencode_tool.jsonl`
- Test: `tests/AgentWorkspace.Tests/OpenCodeAdapterTests.cs`

**Interfaces:**
- Produces:
  - `sealed record AcpError(int Code, string Message, string ErrorName, int? Status, long? RetryAfterMs)`
  - `sealed class AcpRpcException(AcpError error) : Exception { AcpError Error }`
  - `sealed class AcpRpc : IAsyncDisposable` with the members of `CodexRpc` (`RequestAsync`, `RespondAsync`, `RespondErrorAsync`, `OnNotification`, `OnServerRequest`, `OnDiagnostic`, `OnClosed`, `Transport`, `IsClosed`, `StderrTail`). A JSON-RPC error response throws `AcpRpcException`; process exit throws `ProviderException(ProcessExited)`. `RequestAsync` takes `TimeSpan? timeout`; null waits until the answer or process exit (used for `session/prompt`).
  - `sealed class OpenCodeMapperState { string LastAgentMessage; decimal? CostUsd; bool InterruptRequested; string? RejectedSummary; }`
  - `static IEnumerable<AgentEvent> OpenCodeEventMapper.MapUpdate(JsonElement update, OpenCodeMapperState s)`: `update` is `params.update` of a `session/update`
  - `static IEnumerable<AgentEvent> OpenCodeEventMapper.MapPromptResult(JsonElement result, OpenCodeMapperState s)`
  - `static IEnumerable<AgentEvent> OpenCodeEventMapper.MapPromptError(AcpError e, OpenCodeMapperState s, DateTimeOffset now)`
  - `static ProviderErrorKind OpenCodeEventMapper.Classify(AcpError e)`

Whether `AcpRpc` shares code with `CodexRpc` is the implementer's choice; the Codex behaviour must not change.

Mapping:

| `sessionUpdate` | Events |
|---|---|
| `agent_message_chunk` | `TextDelta(messageId, content.text)`; text appended to the state's per-message buffer and `LastAgentMessage` |
| `agent_thought_chunk` | `ReasoningSummary(content.text)` when the text is not empty |
| `tool_call` | nothing; remember `toolCallId` → `name` |
| `tool_call_update`, status `in_progress`, first for this call | `ToolCallStarted(toolCallId, name, rawInput JSON)` |
| `tool_call_update`, status `completed` or `failed` | `ToolCallStarted` if not yet sent; `ToolCallCompleted(toolCallId, name, joined text of content[].content.text, IsError: failed)`; for `completed` with `kind` `edit`, `delete` or `move`: one `FileOperationObserved(path, kind)` per `locations[].path` |
| `usage_update` | nothing; remember `cost.amount` |
| anything else (`available_commands_update`, `session_info_update`, `config_option_update`, …) | nothing |

`MapPromptResult`: one `MessageCompleted` per buffered message, `UsageReported(usage.inputTokens, usage.outputTokens, 0, CostUsd, raw)`, then `TurnCompleted`: `stopReason` `end_turn` → `Completed`; `cancelled` with `InterruptRequested` → `Interrupted`; `cancelled` with `RejectedSummary` → `Failed`, error `"OpenCode ended the turn after a rejected request: <summary>"`; any other reason → `Failed`, error `"OpenCode stopped: <stopReason>"`.

`Classify`: `ErrorName` `provider.quota` or `Status` 429 → `UsageLimit`; `provider.transport` → `Unreachable`; code -32000 or `Status` 401/403 → `AuthenticationRequired`; `Status` 404 or `ErrorName` containing `model` → `ModelUnavailable`; else `Other`.

`MapPromptError`: for `UsageLimit` first `UsageLimitStatus("", true, RetryAfterMs is > 0 ? now + that : null, raw)`; then `ProviderError(kind, message)`; then `TurnCompleted(Failed, LastAgentMessage, message)`.

Fixtures are the lines OpenCode 2.6.7 sent in the probe, one JSON object per line, with session IDs replaced by `ses_test`. `opencode_chat.jsonl`: the `agent_message_chunk` ("hello from fake", messageId `msg_1`) and `usage_update` (`used` 14, `size` 200000, `cost.amount` 0) notifications. `opencode_tool.jsonl`: `tool_call` (call_1, name `write`, kind `edit`, status `pending`), `tool_call_update` `in_progress` with `rawInput` `{"path":"probe.txt","filePath":"probe.txt","content":"hi"}` and `locations` `[{"path":"C:\\work\\probe.txt"}]`, `tool_call_update` `completed` with content text `"Created file successfully: probe.txt"`. The exact field layout is in the spec's "Verified" section and in the probe output quoted in Task 6.

- [ ] **Step 1: Write the fixtures and the failing tests**

```csharp
[Fact] public void Chat_fixture_maps_to_text_and_usage()
// MapUpdate over opencode_chat.jsonl: one TextDelta("msg_1","hello from fake").
// MapPromptResult({"stopReason":"end_turn","usage":{"inputTokens":11,"outputTokens":3,"totalTokens":14}}):
// MessageCompleted("msg_1","hello from fake"), UsageReported(11,3,0,0m,…), TurnCompleted(Completed,"hello from fake",null).

[Fact] public void Tool_fixture_maps_to_one_start_one_completion_and_a_file_operation()
// ToolCallStarted("call_1","write", json containing "probe.txt"), ToolCallCompleted("call_1","write","Created file successfully: probe.txt",false),
// FileOperationObserved(@"C:\work\probe.txt","edit"). Exactly one ToolCallStarted.

[Theory]
[InlineData(-32003, "provider.quota", 429, 120000L, ProviderErrorKind.UsageLimit)]
[InlineData(-32603, "provider.transport", null, null, ProviderErrorKind.Unreachable)]
[InlineData(-32000, "", null, null, ProviderErrorKind.AuthenticationRequired)]
[InlineData(-32603, "", 500, null, ProviderErrorKind.Other)]
public void Error_classification(int code, string name, int? status, long? retry, ProviderErrorKind kind)

[Fact] public void Quota_error_reports_the_reset_time()
// MapPromptError(quota, retryAfterMs 120000, now T0): UsageLimitStatus("", true, T0 + 2 min, …), ProviderError(UsageLimit,"quota exceeded"), TurnCompleted(Failed).

[Fact] public void Cancelled_turn_outcomes()
// stopReason "cancelled": InterruptRequested → Interrupted; RejectedSummary "git status" → Failed with error containing "rejected request: git status".

[Fact] public async Task Rpc_keeps_error_data_and_fails_pending_requests_on_exit()
// FakeTransport answers id 1 with {"error":{"code":-32003,"message":"quota exceeded","data":{"errorName":"provider.quota","status":429,"retryAfterMs":120000}}}:
// RequestAsync throws AcpRpcException with those values. A second pending request then throws ProviderException(ProcessExited) after transport.Exit(1).
```

- [ ] **Step 2: Run** `dotnet test tests/AgentWorkspace.Tests --filter OpenCodeAdapterTests`. Expected: compile failure.
- [ ] **Step 3: Implement** `AcpRpc` and `OpenCodeEventMapper`.
- [ ] **Step 4: Run.** Expected: PASS.
- [ ] **Step 5: Commit** `Add the ACP client and OpenCode event mapping`.

---

### Task 6: Session and provider

**Files:**
- Create: `src/AgentWorkspace.Providers.OpenCode/OpenCodeSession.cs`, `OpenCodeProvider.cs`, `tests/fixtures/opencode_permission.jsonl`
- Test: `tests/AgentWorkspace.Tests/OpenCodeAdapterTests.cs`

**Interfaces:**
- Consumes: Task 4 (`OpenCodeConfig`, `OpenCodePolicy`, `OpenCodeEndpoint`), Task 5 (`AcpRpc`, mapper), `TurnPump.PumpAsync` as `CodexSession` uses it.
- Produces:
  - `sealed class OpenCodeProviderOptions { string ExecutablePath = "opencode"; string ConfigDirectory = ""; }`
  - `sealed class OpenCodeProvider(OpenCodeProviderOptions options, ISecretRedactor redactor, OpenCodeEndpoint? endpoint = null, Func<IReadOnlyCollection<string>>? customIds = null, LineTransportFactory? transportFactory = null) : IAgentProvider`
    - `Id`: `endpoint?.Id ?? "opencode"`; `DisplayName`: `endpoint?.Name ?? "OpenCode"`
    - `const string ProviderId = "opencode"`
  - `OpenCodeSession : IAgentSession`, created by `static Task<OpenCodeSession> CreateAsync(AcpRpc rpc, SessionOptions o, string modelValue, string configPath, ISecretRedactor redactor, CancellationToken ct)`

Behaviour:

- **Process start** (all three provider operations): write `OpenCodeConfig.Build(endpoint, policy)` to `<ConfigDirectory>/<name>.json` (`<LocalSessionId>` for sessions, a GUID for status and models), start `opencode acp` with environment `OPENCODE_CONFIG=<that file>` and, when `endpoint` is set, `KeyVariable(endpoint.Id)=<ApiKey>`. Register the key with the redactor first. Delete the file when the process is disposed.
- **Handshake:** `initialize` with `{ "protocolVersion": 1, "clientCapabilities": {}, "clientInfo": { "name": "agentworkspace", "version": "0.1.0" } }`.
- **`ListModelsAsync`:** `session/new` with `cwd` = user profile and `mcpServers: []`; read the option with `id` `model` from `configOptions` (flatten grouped options). Custom provider: keep values starting with `<endpoint.Id>/`, strip that prefix for `ModelInfo.Id`. Built-in: drop values whose first segment is in `customIds()`, keep the full value as `Id`. `DisplayName` is the option's `name`. Efforts: values of the `effort` option when present, minus `default`. `IsDefault` when the value equals the option's `currentValue`. Then `session/delete` for the throwaway session; ignore its failure.
- **`GetStatusAsync`:** executable not found → as the other adapters. Else `--version`, then the model list: custom provider with no models → `Authenticated: false`, error `"No models from <BaseUrl>. Check the URL and the API key."`; otherwise `Authenticated: true`, description `"<n> models"`.
- **`StartSessionAsync`:** working directory must exist. `session/new` or, with `ResumeProviderSessionId`, `session/resume`; params `cwd`, `additionalDirectories`, `mcpServers` (the orchestrator server as `{ "type": "http", "name", "url", "headers": [ { "name": "Authorization", "value": "Bearer <token>" } ] }` when `OrchestratorMcp` is set and Delegation is not Deny; token registered with the redactor). Then `session/set_config_option` `model` with `<endpoint.Id>/<Model>` (custom) or `<Model>` (built-in), skipped when `Model` is empty; then `effort` when `Effort` is not empty and the session reports that option. A model value missing from the option list → `ProviderException(ModelUnavailable)`.
- **`RunTurnAsync`:** `session/prompt` with `prompt: [ { "type": "text", "text": <prompt> } ]`; on the first turn of a new (not resumed) session with a non-empty `RolePrompt`, a first block `{ "type": "text", "text": <RolePrompt>, "annotations": { "audience": ["assistant"] } }`. The request runs with no timeout in the background; its result or `AcpRpcException` goes through the mapper into the turn channel. Events are pumped with `TurnPump.PumpAsync` exactly as in `CodexSession`.
- **`session/request_permission`:** classify with `OpenCodePolicy.Classify` from `toolCall.kind`, `toolCall.name`, `toolCall.rawInput.command`, `toolCall.locations[].path`. Answer shape: `{ "outcome": { "outcome": "selected", "optionId": "once" | "always" | "reject" } }`. Allow → `once` + `ApprovalAutoResolved`; Deny → `reject` + `ApprovalAutoResolved` and `RejectedSummary` set; Ask → `ApprovalRequested`, answered later by `RespondToApprovalAsync` (`Allow` → `once`, `AllowAlways` → `always` and the grant key remembered as in `CodexSession`, `Deny` → `reject` and `RejectedSummary` set, `Cancelled` → `{ "outcome": { "outcome": "cancelled" } }`). Summary: the command for `execute`, else `toolCall.title`; redacted. Any other server request → JSON-RPC error -32601.
- **`InterruptAsync`:** set `InterruptRequested`, send the `session/cancel` notification `{ "sessionId": … }`.
- **Process exit:** as `CodexSession.OnClosed`: pending approvals become `ApprovalAutoResolved(…, Cancelled, "process exited")`, an active turn ends with `ProviderError(ProcessExited)` and `TurnCompleted(Failed)`.

Observed permission request, for the fixture `opencode_permission.jsonl` (server request `id` 0):

```json
{"jsonrpc":"2.0","id":0,"method":"session/request_permission","params":{"sessionId":"ses_test","toolCall":{"toolCallId":"call_1","name":"shell","title":"git status","kind":"execute","status":"pending","locations":[{"path":"C:/work"}],"rawInput":{"command":"git status","cwd":"C:/work"}},"options":[{"optionId":"once","kind":"allow_once","name":"Allow once"},{"optionId":"always","kind":"allow_always","name":"Always allow"},{"optionId":"reject","kind":"reject_once","name":"Reject"}]}}
```

- [ ] **Step 1: Write the failing tests** with `FakeTransport` scripted through `OnWrite` (answer `initialize`, `session/new` with a `configOptions` list, `session/set_config_option`, `session/prompt`):

```csharp
[Fact] public async Task Custom_provider_lists_only_its_models_without_the_prefix()
// model option values: ["custom_m/fake-coder","custom_m/org/model","custom_m/qwen3.5:9b-32k","ollama/gemma4:26b","opencode/big-pickle"]
// custom_m provider → ids ["fake-coder","org/model","qwen3.5:9b-32k"]
// built-in provider with customIds ["custom_m"] → ids ["ollama/gemma4:26b","opencode/big-pickle"]

[Fact] public async Task Start_passes_the_key_only_in_the_environment()
// captured ProcessHostOptions: Arguments == ["acp"]; Environment["AGENTWORKSPACE_KEY_CUSTOM_M"] == "sekret-123";
// Environment["OPENCODE_CONFIG"] names an existing file under ConfigDirectory whose text lacks "sekret-123";
// no written line contains "sekret-123"; redactor.Redact("x sekret-123") lacks the key;
// neither XDG_CONFIG_HOME nor OPENCODE_CONFIG_DIR is set; the file is gone after DisposeAsync.

[Fact] public async Task Start_selects_the_prefixed_model_and_rejects_an_unknown_one()
// Model "org/model" → set_config_option value "custom_m/org/model". Model "nope" → ProviderException(ModelUnavailable).

[Fact] public async Task Role_prompt_is_sent_once_as_assistant_context()
// first RunTurnAsync: prompt[0].annotations.audience == ["assistant"], prompt[1].text == the prompt; second turn: one block.
// a resumed session sends no role block.

[Fact] public async Task Permission_request_follows_the_policy()
// Writer policy, fixture request (git status): ApprovalRequested(category Commands, tool "shell", summary "git status");
// RespondToApprovalAsync(id, AllowAlways) writes optionId "always"; a second identical request is answered "once" without a new ApprovalRequested.
// ReadOnly policy: answered "reject", ApprovalAutoResolved(Deny), and the following result stopReason "cancelled" gives TurnCompleted(Failed) naming "git status".

[Fact] public async Task Interrupt_sends_session_cancel_and_ends_interrupted()

[Fact] public async Task Process_exit_fails_the_turn_and_cancels_pending_approvals()
// during a turn with one pending approval: transport.Exit(1) → ApprovalAutoResolved(Cancelled), ProviderError(ProcessExited), TurnCompleted(Failed).

[Fact] public async Task Unreachable_endpoint_error_reaches_the_turn()
// prompt answered with error -32603 / errorName provider.transport → ProviderError(Unreachable), TurnCompleted(Failed).
```

- [ ] **Step 2: Run** the filter `OpenCodeAdapterTests`. Expected: compile failure.
- [ ] **Step 3: Implement** `OpenCodeSession` and `OpenCodeProvider`. `Capabilities`: every member `NotVerified`, `OsSandbox` `Unsupported`, notes "Not yet verified against a real OpenCode."
- [ ] **Step 4: Run** `dotnet test tests/AgentWorkspace.Tests`. Expected: all pass.
- [ ] **Step 5: Commit** `Add the OpenCode session and provider`.

---

### Task 7: Wire providers to settings

**Files:**
- Modify: `src/AgentWorkspace.Desktop/Services/AppHost.cs:122-125`, `SettingsService.cs` (constructor, `Apply`)
- Test: `tests/AgentWorkspace.Tests/CustomEndpointTests.cs`

**Interfaces:**
- Consumes: Task 2 (`ProviderRegistry.SetDynamic`), Task 3 (settings, `ISecretProtector`), Task 6 (`OpenCodeProvider`, `OpenCodeProviderOptions`).
- Produces: `SettingsService` constructor additionally takes `OpenCodeProviderOptions`, `ProviderRegistry`, `ISecretProtector`, `ISecretRedactor`. `AppHost` registers `OpenCodeProviderOptions` (with `ConfigDirectory = <data dir>/opencode`), the built-in `OpenCodeProvider` as a third fixed `IAgentProvider`, and `ISecretProtector`.

`Apply`: set `OpenCodeProviderOptions.ExecutablePath`. When the path or the endpoint list differs from the last applied one: build one `OpenCodeProvider` per enabled endpoint (key = `Unprotect(ProtectedApiKey) ?? ""`), call `registry.SetDynamic`, `live.InvalidateModelCache()`, and wake the scheduler the way the agent-change path added in commit `7ed3dd6` does. The built-in provider's `customIds` returns the IDs of all configured endpoints. At startup, delete leftover files in `<data dir>/opencode`.

An endpoint whose stored key is not empty but cannot be unprotected is still registered; its status reports `"Stored key unreadable. Enter it again in Settings."` instead of contacting the endpoint.

- [ ] **Step 1: Write the failing tests**

```csharp
[Fact] public async Task Saving_endpoints_registers_and_removes_providers()
// Save with endpoints Magnitude (enabled) and Other (disabled): registry ids contain "opencode" and "custom_magnitude", not "custom_other";
// Find("custom_magnitude").DisplayName == "Magnitude". Save with none: only the fixed providers remain. Registry.Changed raised each time.

[Fact] public async Task Removing_a_referenced_endpoint_leaves_the_agent_unusable_not_broken()
// Agent with ProviderId "custom_magnitude"; save settings without that endpoint:
// FallbackSelector.Choose(...).PrimaryProblem contains "Unknown provider 'custom_magnitude'"; no exception.

[Fact] public async Task Unreadable_key_is_reported_not_thrown()
// endpoint with ProtectedApiKey "not base64!": provider registered; GetStatusAsync().Error contains "Stored key unreadable".
```

- [ ] **Step 2: Run** the filter `CustomEndpointTests`. Expected: FAIL.
- [ ] **Step 3: Implement.**
- [ ] **Step 4: Run** `dotnet test tests/AgentWorkspace.Tests`. Expected: all pass.
- [ ] **Step 5: Commit** `Register OpenCode and custom endpoints from the settings`.

---

### Task 8: Settings screen

**Files:**
- Modify: `src/AgentWorkspace.Desktop/ViewModels/SettingsViewModel.cs`, `src/AgentWorkspace.Desktop/Views/SettingsWindow.axaml:13-28`
- Test: `tests/AgentWorkspace.Tests/DesktopTests.cs`

**Interfaces:**
- Consumes: Task 3 and Task 7.
- Produces:
  - `sealed partial class CustomEndpointRow : ObservableObject` with `Id`, `Name`, `BaseUrl`, `NewApiKey`, `HasStoredKey`, `ModelsText` (one ID per line or comma separated), `Enabled`, `Problem`, `TestResult`; `string KeyState` is `"stored"`, `"not set"` or `"will be replaced on save"`
  - `SettingsViewModel.OpenCodePath`, `ObservableCollection<CustomEndpointRow> Endpoints`, commands `AddEndpointCommand`, `RemoveEndpointCommand(CustomEndpointRow)`, `TestEndpointCommand(CustomEndpointRow)`

Behaviour:

- Layout as sketched in the spec under "Settings and registry": the OpenCode executable row in the existing grid, below it the heading "Custom endpoints (run through OpenCode)" with Add, and one card per endpoint with name, base URL (placeholder `http://host:port/v1`), API key box (password characters, always empty on load), model IDs, Enabled, Test, Remove.
- Replace the tab's intro sentence with: "Providers are the command-line agents installed on this machine; they use their own login. Custom endpoints are OpenAI-compatible servers that run through OpenCode; their API keys are stored encrypted for your Windows user."
- Save: a row with a `BaseUrlProblem` or a blank name sets `Problem` on the row and blocks saving with the existing `Message` mechanism. A non-empty `NewApiKey` is protected and replaces the stored key; an empty one keeps it. New rows get their ID from `SettingsService.EndpointId`; existing IDs never change. When `ISecretProtector.IsSupported` is false and a key was entered, saving is refused with "API keys can only be stored on Windows."
- Remove: when agents or fallback entries reference the endpoint, `Message` names them ("Still used by: …. They will have no provider until you change them.") and the row is removed on the second click.
- Test: saves nothing; runs `GetStatusAsync` on a temporary `OpenCodeProvider` built from the row (new key if entered, else the stored one) and shows `"<n> models"` or the error in `TestResult`.
- After a save, `Providers` (the provider info cards) and `ProviderIds` are rebuilt from the registry on `IProviderRegistry.Changed`, on the UI thread.

- [ ] **Step 1: Write the failing tests** using the existing `DesktopTests` host:

```csharp
[Fact] public async Task Endpoint_added_in_settings_becomes_a_provider()
// AddEndpoint; Name "Magnitude", BaseUrl "http://127.0.0.1:1/v1", NewApiKey "sekret-123"; Save:
// Settings.Current.CustomEndpoints[0].Id == "custom_magnitude", ProtectedApiKey non-empty and != "sekret-123";
// vm.ProviderIds contains "custom_magnitude"; vm.Providers has a card named "Magnitude";
// the row now has HasStoredKey true and NewApiKey "".

[Fact] public async Task Saving_without_a_new_key_keeps_the_stored_one()
[Fact] public async Task Invalid_url_blocks_saving_and_marks_the_row()
[Fact] public async Task Removing_a_used_endpoint_names_the_agents_first()
```

- [ ] **Step 2: Run** `dotnet test tests/AgentWorkspace.Tests --filter DesktopTests`. Expected: FAIL.
- [ ] **Step 3: Implement** the view model parts and the XAML.
- [ ] **Step 4: Run** `dotnet test tests/AgentWorkspace.Tests`. Expected: all pass.
- [ ] **Step 5: Run the app** (`dotnet run --project src/AgentWorkspace.Desktop`), open Settings > Providers, add an endpoint, save, reopen. Expected: the endpoint is listed with "API key: stored", the key box is empty, and the endpoint appears in an agent's provider list.
- [ ] **Step 6: Commit** `Edit custom endpoints in the settings`.

---

### Task 9: Verify against the real OpenCode, set capabilities, document

**Files:**
- Create: `tests/AgentWorkspace.IntegrationTests/RealOpenCodeTests.cs`, `tests/AgentWorkspace.IntegrationTests/Support/FakeOpenAiEndpoint.cs`
- Modify: `src/AgentWorkspace.Providers.OpenCode/OpenCodeProvider.cs` (capabilities), `OpenCodePolicy.cs` (if a resource name is wrong), `docs/PROVIDERS.md`, `docs/ARCHITECTURE.md`

**Interfaces:**
- Consumes: everything above.
- Produces: `FakeOpenAiEndpoint` — an in-process `HttpListener` on a free localhost port serving `GET /v1/models` (two models, requires `Authorization: Bearer <key>`) and `POST /v1/chat/completions` as an SSE stream, with a mode per test: plain text answer, one tool call by tool name with given arguments, HTTP 401, HTTP 429 with `retry-after`.

Tests skip (as the existing real-provider tests do) when `opencode` is not on the path. Each uses a temporary git-initialised working directory and a custom endpoint pointing at the fake.

- [ ] **Step 1: Write the integration tests**, one per item:
  1. Chat turn: text arrives, `UsageReported` has the fake's token counts.
  2. Models: the custom provider lists exactly the fake's two models.
  3. Write under the Writer policy succeeds and `FileOperationObserved` names the file; under ReadOnly the file is not created.
  4. Shell under ReadOnly does not run even when the working directory holds an `opencode.json` with an allow-all rule.
  5. Each `DeniedResources` entry other than `shell:*` blocks its tool (`read`, `glob`, `grep`, `edit`, `webfetch`, `websearch`): the tool call fails without a permission request.
  6. Interrupt during a turn (fake delays its answer): `TurnCompleted(Interrupted)` within 15 seconds.
  7. Resume: second process, same session ID, next prompt answered; the fake receives the first exchange in the request body.
  8. `additionalDirectories`: a write into the additional directory is classified as Write, one outside both as ExternalDirectories.
  9. Role prompt: the fake's first request body contains the role text.
  10. Orchestrator MCP: start a session with `OrchestratorMcp` pointing at a test HTTP listener; the listener receives a request carrying the bearer token.
  11. 401 → `AuthenticationRequired`; 429 → `UsageLimit` with a reset about 2 minutes ahead; endpoint stopped → `Unreachable`.
  12. The key does not appear in any event or in the session's raw diagnostics.
- [ ] **Step 2: Run** `dotnet test tests/AgentWorkspace.IntegrationTests --filter RealOpenCodeTests`. Fix the adapter where the real behaviour differs from the plan; when a difference contradicts the spec rather than a detail, stop and report it instead of working around it.
- [ ] **Step 3: Set capabilities** from the results: `Supported` for what a passing test proves, `NotVerified` otherwise, with the OpenCode version in `Notes`. If test 10 does not pass, `StartSessionAsync` refuses coordinator sessions with `Unsupported`, as the Codex adapter does.
- [ ] **Step 4: Document** in `docs/PROVIDERS.md`: an OpenCode column in the capability matrix, and a section "OpenCode adapter" with the transport, the generated config, permission enforcement and its residual gap, key handling and the readable-by-the-agent limit, error mapping, "Custom endpoints", and an evidence list naming the tests. In `docs/ARCHITECTURE.md`: the changeable registry and the unreachable block.
- [ ] **Step 5: Run** `dotnet build AgentWorkspace.sln` and `dotnet test tests/AgentWorkspace.Tests`. Expected: clean, all pass.
- [ ] **Step 6: Commit** `Verify the OpenCode adapter against the real CLI and document it`.

---

## After the last task

Not part of any task, and needs the user: add the Magnitude endpoint in Settings with the real API key (`http://192.168.1.107:10100/inference/v1`), press Test, and run one worker task on it. Nothing in this plan was checked against that server.
