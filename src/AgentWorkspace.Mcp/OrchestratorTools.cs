using System.Text.Json.Nodes;

namespace AgentWorkspace.Mcp;

/// <summary>Tool contracts exposed to the coordinator. See docs/MCP_TOOLS.md.</summary>
public static class OrchestratorTools
{
    private static JsonObject Str(string desc, int max = 20000) => new() { ["type"] = "string", ["description"] = desc, ["maxLength"] = max };
    private static JsonObject StrArray(string desc, int maxItems = 200) => new() { ["type"] = "array", ["description"] = desc, ["maxItems"] = maxItems, ["items"] = new JsonObject { ["type"] = "string", ["maxLength"] = 2000 } };
    private static JsonObject Obj(JsonObject props, params string[] required) => new()
    {
        ["type"] = "object", ["properties"] = props, ["required"] = new JsonArray(required.Select(r => (JsonNode)r).ToArray()), ["additionalProperties"] = false,
    };

    private static JsonObject TaskProps(bool batch)
    {
        var p = new JsonObject
        {
            ["agent_id"] = Str("ID of the agent to assign (from list_agents).", 200),
            ["title"] = Str("Short task title.", 300),
            ["instructions"] = Str("Complete, self-contained instructions. The worker does not see this conversation.", 100000),
            ["working_directory"] = Str("Authorized directory reference: 'primary' (default), or the exact path of one of the project's directories.", 1000),
            ["depends_on"] = StrArray(batch ? "Task IDs or batch keys that must complete first." : "Task IDs that must complete first."),
            ["priority"] = new JsonObject { ["type"] = "integer", ["description"] = "Higher runs first. Default 0.", ["minimum"] = -100, ["maximum"] = 100 },
            ["intent"] = new JsonObject { ["type"] = "string", ["enum"] = new JsonArray("read", "write"), ["description"] = "'write' if the task may modify files. Writers on overlapping directories run one at a time. Default 'read'." },
            ["file_scope"] = StrArray("Advisory list of files/directories the task should confine itself to."),
            ["completion_criteria"] = Str("How the worker knows it is done.", 10000),
            ["idempotency_key"] = Str("Stable key; repeating a call with the same key returns the existing task instead of creating another.", 200),
            ["exclusive"] = new JsonObject { ["type"] = "boolean", ["description"] = "Run this task alone, for a benchmark or another measurement: it starts when no other task runs, and no other task starts until it has finished. Default false." },
        };
        if (batch) p["key"] = Str("Local key to reference this task from depends_on within the same batch.", 100);
        return p;
    }

    private static readonly JsonObject Timeout = new() { ["type"] = "integer", ["description"] = "Maximum seconds to wait (bounded by the server). If it elapses, end your turn; you are resumed automatically when results arrive.", ["minimum"] = 0, ["maximum"] = 3600 };

    public static IReadOnlyList<McpToolDefinition> All { get; } =
    [
        new("list_agents", "List the agents of the current team that can be assigned tasks, with their roles, what they may do (write, run commands, commit, push), priority, execution (foreground or background) and current load. Disabled agents are not listed.", Obj(new JsonObject())),
        new("get_agent_status", "Get current state of one agent: running and queued tasks.", Obj(new JsonObject { ["agent_id"] = Str("Agent ID.", 200) }, "agent_id")),
        new("create_task", "Persist a task WITHOUT scheduling it. Use delegate_task with task_id to schedule it later. Returns the task ID.", Obj(TaskProps(false), "agent_id", "title", "instructions")),
        new("delegate_task", "Assign work to an agent. Either pass task_id of a task from create_task, or the full task fields to create and schedule in one step. Returns immediately with the task ID; the task runs in the background.",
            Obj(Merge(TaskProps(false), new JsonObject { ["task_id"] = Str("Existing task created with create_task.", 200) }))),
        new("delegate_batch", "Create and schedule several tasks atomically. Tasks may depend on each other via 'key'. Dependency cycles are rejected.",
            Obj(new JsonObject { ["tasks"] = new JsonObject { ["type"] = "array", ["minItems"] = 1, ["maxItems"] = 50, ["items"] = Obj(TaskProps(true), "agent_id", "title", "instructions") } }, "tasks")),
        new("list_tasks", "List tasks of the current workflow with their actual states.", Obj(new JsonObject { ["states"] = StrArray("Optional state filter.", 20) })),
        new("get_task_status", "Get the state, attempts and timing of a task.", Obj(new JsonObject { ["task_id"] = Str("Task ID.", 200) }, "task_id")),
        new("get_task_result", "Get the structured result of a finished task.", Obj(new JsonObject { ["task_id"] = Str("Task ID.", 200) }, "task_id")),
        new("wait_for_task", "Wait (bounded) for one task to finish and return its result.", Obj(new JsonObject { ["task_id"] = Str("Task ID.", 200), ["timeout_seconds"] = Timeout.DeepClone() }, "task_id")),
        new("wait_for_tasks", "Wait (bounded) for several tasks. mode 'all' (default) or 'any'.",
            Obj(new JsonObject { ["task_ids"] = StrArray("Task IDs."), ["mode"] = new JsonObject { ["type"] = "string", ["enum"] = new JsonArray("all", "any") }, ["timeout_seconds"] = Timeout.DeepClone() }, "task_ids")),
        new("cancel_task", "Cancel a task. Running provider turns are interrupted; dependent tasks are cancelled too.", Obj(new JsonObject { ["task_id"] = Str("Task ID.", 200), ["reason"] = Str("Why.", 2000) }, "task_id")),
        new("retry_task", "Explicitly retry a failed or cancelled task as a new attempt. Subject to attempt budgets. Interrupted write tasks need a user recovery decision first.",
            Obj(new JsonObject { ["task_id"] = Str("Task ID.", 200), ["additional_instructions"] = Str("Extra guidance for the new attempt.", 20000) }, "task_id")),
        new("send_agent_message", "Queue a follow-up for the worker session that executed a finished task. The session is resumed with its context while its provider is usable; otherwise a fresh session gets the earlier task's instructions and result. Returns a new task ID for the follow-up.",
            Obj(new JsonObject { ["task_id"] = Str("Finished task whose worker session should continue.", 200), ["message"] = Str("Follow-up instructions.", 100000), ["intent"] = new JsonObject { ["type"] = "string", ["enum"] = new JsonArray("read", "write") } }, "task_id", "message")),
        new("request_review", "Schedule an independent review/verification of a finished task by a different agent. The workflow cannot complete while the review is pending.",
            Obj(new JsonObject { ["task_id"] = Str("Task to review.", 200), ["reviewer_agent_id"] = Str("Agent that reviews (must differ from the author).", 200), ["instructions"] = Str("What to verify.", 20000) }, "task_id", "reviewer_agent_id")),
        new("request_user_input", "Ask the user for a decision. The request is persisted and shown to the user; end your turn afterwards. You are resumed with the answer.",
            Obj(new JsonObject { ["question"] = Str("The question.", 5000), ["options"] = StrArray("Optional answer choices.", 10) }, "question")),
        new("complete_workflow", "Request completion of the current workflow. Rejected while tasks, reviews or user input are still pending, and, if the user requires independent review, while a completed write task has no later completed review by another agent.", Obj(new JsonObject { ["summary"] = Str("Final summary for the user.", 50000) }, "summary")),
    ];

    public static IReadOnlySet<string> CoordinatorToolNames { get; } = All.Select(t => t.Name).ToHashSet();

    private static JsonObject Merge(JsonObject a, JsonObject b)
    {
        foreach (var kv in b.ToList()) { b.Remove(kv.Key); a[kv.Key] = kv.Value; }
        return a;
    }
}
