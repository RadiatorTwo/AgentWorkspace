using System.Text.Json;
using System.Text.Json.Serialization;
using AgentWorkspace.Core.Abstractions;
using AgentWorkspace.Core.Domain;
using AgentWorkspace.Core.Permissions;
using AgentWorkspace.Core.Providers;
using Microsoft.Data.Sqlite;

namespace AgentWorkspace.Persistence;

public static class Json
{
    public static readonly JsonSerializerOptions Options = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        Converters = { new JsonStringEnumConverter() },
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };
    public static string To<T>(T v) => JsonSerializer.Serialize(v, Options);
    public static T From<T>(string s) => JsonSerializer.Deserialize<T>(s, Options)!;
}

public sealed class ProjectStore(Database db) : IProjectStore
{
    public Task<IReadOnlyList<Project>> ListAsync() => db.ReadAsync<IReadOnlyList<Project>>(c =>
    {
        var dirs = c.Query(null, "SELECT project_id, path FROM project_directories ORDER BY project_id, ordinal;", r => (r.GetString(0), r.GetString(1))).ToLookup(x => x.Item1, x => x.Item2);
        return c.Query(null, "SELECT * FROM projects ORDER BY last_opened_at DESC;", r => Map(r, dirs[r.S("id")].ToList()));
    });

    public async Task<Project?> GetAsync(string id) => (await ListAsync().ConfigureAwait(false)).FirstOrDefault(p => p.Id == id);

    private static Project Map(SqliteDataReader r, IReadOnlyList<string> dirs) => new()
    {
        Id = r.S("id"), Name = r.S("name"), PrimaryDirectory = r.S("primary_directory"), AdditionalDirectories = dirs, Group = r.S("grp"),
        Instructions = r.S("instructions"), TeamId = r.Str("team_id"), CreatedAt = r.T("created_at"), LastOpenedAt = r.T("last_opened_at"),
    };

    public Task UpsertAsync(Project p) => db.WriteAsync((c, tx) =>
    {
        c.Exec(tx, """
            INSERT INTO projects(id, name, primary_directory, grp, instructions, team_id, created_at, last_opened_at)
            VALUES ($id,$n,$d,$g,$i,$t,$c,$l)
            ON CONFLICT(id) DO UPDATE SET name=$n, primary_directory=$d, grp=$g, instructions=$i, team_id=$t, last_opened_at=$l;
            """, ("$id", p.Id), ("$n", p.Name), ("$d", p.PrimaryDirectory), ("$g", p.Group), ("$i", p.Instructions), ("$t", p.TeamId), ("$c", p.CreatedAt.Ticks()), ("$l", p.LastOpenedAt.Ticks()));
        c.Exec(tx, "DELETE FROM project_directories WHERE project_id=$id;", ("$id", p.Id));
        for (var i = 0; i < p.AdditionalDirectories.Count; i++)
            c.Exec(tx, "INSERT OR IGNORE INTO project_directories(project_id, path, ordinal) VALUES ($id,$p,$o);", ("$id", p.Id), ("$p", p.AdditionalDirectories[i]), ("$o", i));
    });

    public Task DeleteAsync(string id) => db.WriteAsync((c, tx) => { c.Exec(tx, "DELETE FROM projects WHERE id=$id;", ("$id", id)); });
}

public sealed class AgentStore(Database db) : IAgentStore
{
    private static AgentDefinition Map(SqliteDataReader r) => new()
    {
        Id = r.S("id"), Name = r.S("name"), ProviderId = r.S("provider_id"), Model = r.S("model"), Effort = r.S("effort"), ModelPreference = r.S("model_preference"),
        RoleType = r.En<AgentRoleType>("role_type"), Prompt = r.S("prompt"), Permissions = Json.From<PermissionPolicy>(r.S("permissions_json")),
        MaxConcurrency = r.I("max_concurrency"), ProjectId = r.Str("project_id"), TemplateId = r.Str("template_id"),
        Priority = r.En<AgentPriority>("priority"), Background = r.B("background"), Enabled = r.B("enabled"),
        Fallbacks = ReadFallbacks(r.S("fallbacks_json")),
    };

    private static IReadOnlyList<AgentFallback> ReadFallbacks(string json)
    {
        try { return AgentFallback.Normalize(Json.From<List<AgentFallback?>>(json)); }
        catch (JsonException) { return []; }
    }

    public Task<IReadOnlyList<AgentDefinition>> ListAgentsAsync() => db.ReadAsync<IReadOnlyList<AgentDefinition>>(c => c.Query(null, "SELECT * FROM agents ORDER BY rowid;", Map));
    public Task<AgentDefinition?> GetAgentAsync(string id) => db.ReadAsync(c => c.Query(null, "SELECT * FROM agents WHERE id=$id;", Map, ("$id", id)).FirstOrDefault());

    public Task UpsertAgentAsync(AgentDefinition a) => db.WriteAsync((c, tx) =>
    {
        c.Exec(tx, """
            INSERT INTO agents(id,name,provider_id,model,effort,model_preference,role_type,prompt,permissions_json,max_concurrency,project_id,template_id,fallbacks_json,priority,background,enabled)
            VALUES ($id,$n,$p,$m,$e,$mp,$r,$pr,$pe,$mc,$pj,$t,$fb,$py,$bg,$en)
            ON CONFLICT(id) DO UPDATE SET name=$n, provider_id=$p, model=$m, effort=$e, model_preference=$mp, role_type=$r, prompt=$pr, permissions_json=$pe, max_concurrency=$mc, project_id=$pj, template_id=$t, fallbacks_json=$fb, priority=$py, background=$bg, enabled=$en;
            """, ("$id", a.Id), ("$n", a.Name), ("$p", a.ProviderId), ("$m", a.Model), ("$e", a.Effort), ("$mp", a.ModelPreference), ("$r", a.RoleType.ToString()),
            ("$pr", a.Prompt), ("$pe", Json.To(a.Permissions)), ("$mc", a.MaxConcurrency), ("$pj", a.ProjectId), ("$t", a.TemplateId), ("$fb", Json.To(a.Fallbacks)), ("$py", a.Priority.ToString()), ("$bg", a.Background ? 1 : 0), ("$en", a.Enabled ? 1 : 0));
    });

    public Task DeleteAgentAsync(string id) => db.WriteAsync((c, tx) =>
    {
        c.Exec(tx, "DELETE FROM agents WHERE id=$id;", ("$id", id));
        c.Exec(tx, "DELETE FROM team_members WHERE agent_id=$id;", ("$id", id));
    });

    public Task<IReadOnlyList<TeamDefinition>> ListTeamsAsync() => db.ReadAsync<IReadOnlyList<TeamDefinition>>(c =>
    {
        var members = c.Query(null, "SELECT team_id, agent_id FROM team_members ORDER BY team_id, ordinal;", r => (r.GetString(0), r.GetString(1))).ToLookup(x => x.Item1, x => x.Item2);
        return c.Query(null, "SELECT * FROM teams ORDER BY rowid;", r => new TeamDefinition { Id = r.S("id"), Name = r.S("name"), CoordinatorAgentId = r.S("coordinator_agent_id"), MemberAgentIds = members[r.S("id")].ToList() });
    });

    public async Task<TeamDefinition?> GetTeamAsync(string id) => (await ListTeamsAsync().ConfigureAwait(false)).FirstOrDefault(t => t.Id == id);

    public Task UpsertTeamAsync(TeamDefinition t) => db.WriteAsync((c, tx) =>
    {
        c.Exec(tx, "INSERT INTO teams(id,name,coordinator_agent_id) VALUES ($id,$n,$c) ON CONFLICT(id) DO UPDATE SET name=$n, coordinator_agent_id=$c;", ("$id", t.Id), ("$n", t.Name), ("$c", t.CoordinatorAgentId));
        c.Exec(tx, "DELETE FROM team_members WHERE team_id=$id;", ("$id", t.Id));
        for (var i = 0; i < t.MemberAgentIds.Count; i++)
            c.Exec(tx, "INSERT OR IGNORE INTO team_members(team_id, agent_id, ordinal) VALUES ($id,$a,$o);", ("$id", t.Id), ("$a", t.MemberAgentIds[i]), ("$o", i));
    });

    public Task DeleteTeamAsync(string id) => db.WriteAsync((c, tx) => { c.Exec(tx, "DELETE FROM teams WHERE id=$id;", ("$id", id)); });
}

public sealed class SessionStore(Database db, ISecretRedactor redactor) : ISessionStore
{
    private static AgentSessionRecord Map(SqliteDataReader r) => new()
    {
        Id = r.S("id"), ProjectId = r.S("project_id"), AgentId = r.S("agent_id"), ProviderId = r.S("provider_id"), Kind = r.En<SessionKind>("kind"), Title = r.S("title"),
        ProviderSessionId = r.Str("provider_session_id"), ParentSessionId = r.Str("parent_session_id"), Model = r.S("model"), Effort = r.S("effort"),
        CreatedAt = r.T("created_at"), UpdatedAt = r.T("updated_at"),
    };

    public Task<IReadOnlyList<AgentSessionRecord>> ListSessionsAsync(string projectId) => db.ReadAsync<IReadOnlyList<AgentSessionRecord>>(c =>
        c.Query(null, "SELECT * FROM sessions WHERE project_id=$p ORDER BY updated_at DESC;", Map, ("$p", projectId)));

    public Task<AgentSessionRecord?> GetSessionAsync(string id) => db.ReadAsync(c => c.Query(null, "SELECT * FROM sessions WHERE id=$id;", Map, ("$id", id)).FirstOrDefault());

    public Task UpsertSessionAsync(AgentSessionRecord s) => db.WriteAsync((c, tx) =>
    {
        c.Exec(tx, """
            INSERT INTO sessions(id,project_id,agent_id,provider_id,kind,title,provider_session_id,parent_session_id,model,effort,created_at,updated_at)
            VALUES ($id,$p,$a,$pr,$k,$t,$ps,$pa,$m,$e,$c,$u)
            ON CONFLICT(id) DO UPDATE SET title=$t, provider_session_id=COALESCE($ps, provider_session_id), model=$m, effort=$e, updated_at=$u;
            """, ("$id", s.Id), ("$p", s.ProjectId), ("$a", s.AgentId), ("$pr", s.ProviderId), ("$k", s.Kind.ToString()), ("$t", s.Title), ("$ps", s.ProviderSessionId),
            ("$pa", s.ParentSessionId), ("$m", s.Model), ("$e", s.Effort), ("$c", s.CreatedAt.Ticks()), ("$u", s.UpdatedAt.Ticks()));
    });

    public Task SetProviderSessionIdAsync(string id, string providerSessionId) => db.WriteAsync((c, tx) =>
    {
        var now = DateTimeOffset.UtcNow.UtcTicks;
        var changed = c.Exec(tx, "UPDATE sessions SET provider_session_id=$ps, updated_at=$u WHERE id=$id AND (provider_session_id IS NULL OR provider_session_id<>$ps);", ("$ps", providerSessionId), ("$u", now), ("$id", id));
        if (changed > 0)
            c.Exec(tx, "INSERT INTO agent_sessions(session_id, provider_id, provider_session_id, created_at) SELECT id, provider_id, $ps, $u FROM sessions WHERE id=$id;", ("$ps", providerSessionId), ("$u", now), ("$id", id));
    });

    public Task AppendMessageAsync(ChatMessage m) => db.WriteAsync((c, tx) =>
    {
        c.Exec(tx, "INSERT OR REPLACE INTO messages(id,session_id,role,kind,text,metadata_json,created_at) VALUES ($id,$s,$r,$k,$t,$m,$c);",
            ("$id", m.Id), ("$s", m.SessionId), ("$r", m.Role.ToString()), ("$k", m.Kind), ("$t", redactor.Redact(m.Text)), ("$m", m.MetadataJson), ("$c", m.CreatedAt.Ticks()));
        c.Exec(tx, "UPDATE sessions SET updated_at=$u WHERE id=$s;", ("$u", m.CreatedAt.Ticks()), ("$s", m.SessionId));
    });

    public Task<IReadOnlyList<ChatMessage>> ListMessagesAsync(string sessionId, int limit = 2000) => db.ReadAsync<IReadOnlyList<ChatMessage>>(c =>
    {
        var list = c.Query(null, "SELECT * FROM messages WHERE session_id=$s ORDER BY created_at DESC, rowid DESC LIMIT $l;", r => new ChatMessage
        {
            Id = r.S("id"), SessionId = r.S("session_id"), Role = r.En<MessageRole>("role"), Kind = r.S("kind"), Text = r.S("text"), MetadataJson = r.Str("metadata_json"), CreatedAt = r.T("created_at"),
        }, ("$s", sessionId), ("$l", limit));
        list.Reverse();
        return list;
    });

    public void AppendEvent(string sessionId, string? taskId, string type, string payloadJson)
    {
        var at = DateTimeOffset.UtcNow.UtcTicks;
        var payload = redactor.Redact(payloadJson);
        db.Enqueue((c, tx) => c.Exec(tx, "INSERT INTO events(session_id, task_id, type, payload, at) VALUES ($s,$t,$ty,$p,$a);", ("$s", sessionId), ("$t", taskId), ("$ty", type), ("$p", payload), ("$a", at)));
    }

    public Task<IReadOnlyList<(DateTimeOffset At, string Type, string Payload)>> ListEventsAsync(string sessionId, int limit = 5000) => db.ReadAsync<IReadOnlyList<(DateTimeOffset, string, string)>>(c =>
    {
        var list = c.Query(null, "SELECT at, type, payload FROM events WHERE session_id=$s ORDER BY id DESC LIMIT $l;", r => (new DateTimeOffset(r.GetInt64(0), TimeSpan.Zero), r.GetString(1), r.GetString(2)), ("$s", sessionId), ("$l", limit));
        list.Reverse();
        return list;
    });

    public Task RecordUsageAsync(string sessionId, string providerId, UsageReported u) => db.WriteAsync((c, tx) =>
    {
        c.Exec(tx, "INSERT INTO usage(session_id, provider_id, input_tokens, output_tokens, cached_input_tokens, cost_usd, raw_json, at) VALUES ($s,$p,$i,$o,$c,$cost,$raw,$at);",
            ("$s", sessionId), ("$p", providerId), ("$i", u.InputTokens), ("$o", u.OutputTokens), ("$c", u.CachedInputTokens), ("$cost", u.CostUsd is { } d ? (double)d : null), ("$raw", u.RawJson), ("$at", u.At.Ticks()));
    });

    private const string TreeSql = """
        SELECT * FROM sessions WHERE id=$id OR parent_session_id=$id
            OR id IN (SELECT t.worker_session_id FROM tasks t JOIN workflows w ON w.id=t.workflow_id WHERE w.coordinator_session_id=$id);
        """;

    public Task<IReadOnlyList<AgentSessionRecord>> ListSessionTreeAsync(string id) => db.ReadAsync<IReadOnlyList<AgentSessionRecord>>(c =>
    {
        var tree = c.Query(null, TreeSql, Map, ("$id", id));
        return tree.Any(s => s.Id == id) ? tree : [];
    });

    public Task<SessionDeleteResult> DeleteSessionTreeAsync(string id) => db.WriteAsync((c, tx) =>
    {
        var ids = c.Query(tx, TreeSql, r => r.S("id"), ("$id", id));
        if (!ids.Contains(id)) return new SessionDeleteResult(SessionDeleteOutcome.NotFound, []);
        const string unfinished = "t.state NOT IN ('Completed','Failed','Cancelled','Interrupted')"; // TaskStateMachine.IsTerminal
        var open = Count(c, tx, $"SELECT COUNT(*) FROM tasks t JOIN workflows w ON w.id=t.workflow_id WHERE w.coordinator_session_id=$id AND {unfinished};", ("$id", id));
        foreach (var s in ids) open += Count(c, tx, $"SELECT COUNT(*) FROM tasks t WHERE t.worker_session_id=$s AND {unfinished};", ("$s", s));
        if (open > 0) return new SessionDeleteResult(SessionDeleteOutcome.UnfinishedTasks, []);
        c.Exec(tx, "DELETE FROM workflows WHERE coordinator_session_id=$id;", ("$id", id)); // cascades to tasks, attempts, results, deliveries, user inputs
        foreach (var s in ids)
        {
            c.Exec(tx, "UPDATE tasks SET worker_session_id=NULL WHERE worker_session_id=$s;", ("$s", s));
            c.Exec(tx, "DELETE FROM events WHERE session_id=$s;", ("$s", s));
            c.Exec(tx, "DELETE FROM approvals WHERE session_id=$s;", ("$s", s));
            c.Exec(tx, "DELETE FROM sessions WHERE id=$s;", ("$s", s)); // cascades to messages and agent_sessions
        }
        return new SessionDeleteResult(SessionDeleteOutcome.Deleted, ids);
    });

    private static long Count(SqliteConnection c, SqliteTransaction tx, string sql, params (string Name, object? Value)[] ps) => Convert.ToInt64(c.Scalar(tx, sql, ps) ?? 0L);
}

public sealed class ApprovalStore(Database db) : IApprovalStore
{
    public Task SaveAsync(ApprovalRequest a) => db.WriteAsync((c, tx) =>
    {
        c.Exec(tx, """
            INSERT OR REPLACE INTO approvals(id,session_id,task_id,agent_name,category,tool_name,summary,detail_json,provider_request_id,state,created_at,resolved_at)
            VALUES ($id,$s,$t,$an,$c,$tn,$su,$d,$pr,$st,$ca,$ra);
            """, ("$id", a.Id), ("$s", a.SessionId), ("$t", a.TaskId), ("$an", a.AgentName), ("$c", a.Category.ToString()), ("$tn", a.ToolName), ("$su", a.Summary), ("$d", a.DetailJson),
            ("$pr", a.ProviderRequestId), ("$st", a.State.ToString()), ("$ca", a.CreatedAt.Ticks()), ("$ra", a.ResolvedAt.Ticks()));
    });

    /// <summary>Only a Pending approval can be resolved; a stale or already resolved one returns false.</summary>
    public Task<bool> ResolveAsync(string id, ApprovalState state) => db.WriteAsync((c, tx) =>
        c.Exec(tx, "UPDATE approvals SET state=$st, resolved_at=$t WHERE id=$id AND state='Pending';", ("$st", state.ToString()), ("$t", DateTimeOffset.UtcNow.UtcTicks), ("$id", id)) > 0);

    public Task<IReadOnlyList<ApprovalRequest>> ListAsync(bool pendingOnly) => db.ReadAsync<IReadOnlyList<ApprovalRequest>>(c =>
        c.Query(null, "SELECT * FROM approvals " + (pendingOnly ? "WHERE state='Pending' " : "") + "ORDER BY created_at DESC LIMIT 500;", r => new ApprovalRequest
        {
            Id = r.S("id"), SessionId = r.S("session_id"), TaskId = r.Str("task_id"), AgentName = r.Str("agent_name"), Category = r.En<PermissionCategory>("category"), ToolName = r.S("tool_name"),
            Summary = r.S("summary"), DetailJson = r.S("detail_json"), ProviderRequestId = r.S("provider_request_id"), State = r.En<ApprovalState>("state"), CreatedAt = r.T("created_at"), ResolvedAt = r.NT("resolved_at"),
        }));

    public Task<int> MarkAllPendingStaleAsync() => db.WriteAsync((c, tx) =>
        c.Exec(tx, "UPDATE approvals SET state='Stale', resolved_at=$t WHERE state='Pending';", ("$t", DateTimeOffset.UtcNow.UtcTicks)));
}

public sealed class NotificationStore(Database db) : INotificationStore
{
    public Task UpsertAsync(NotificationRecord n) => db.WriteAsync((c, tx) =>
    {
        c.Exec(tx, """
            INSERT INTO notifications(id,severity,title,detail,source,count,dismissed,first_at,last_at) VALUES ($id,$s,$t,$d,$so,$c,$di,$f,$l)
            ON CONFLICT(id) DO UPDATE SET count=$c, dismissed=$di, last_at=$l;
            """, ("$id", n.Id), ("$s", n.Severity.ToString()), ("$t", n.Title), ("$d", n.Detail), ("$so", n.Source), ("$c", n.Count), ("$di", n.Dismissed ? 1 : 0), ("$f", n.FirstAt.Ticks()), ("$l", n.LastAt.Ticks()));
    });

    public Task<IReadOnlyList<NotificationRecord>> ListAsync(int limit = 500) => db.ReadAsync<IReadOnlyList<NotificationRecord>>(c =>
        c.Query(null, "SELECT * FROM notifications ORDER BY last_at DESC LIMIT $l;", r => new NotificationRecord
        {
            Id = r.S("id"), Severity = r.En<NotificationSeverity>("severity"), Title = r.S("title"), Detail = r.S("detail"), Source = r.S("source"), Count = r.I("count"),
            Dismissed = r.B("dismissed"), FirstAt = r.T("first_at"), LastAt = r.T("last_at"),
        }, ("$l", limit)));

    public Task DismissAllAsync() => db.WriteAsync((c, tx) => { c.Exec(tx, "UPDATE notifications SET dismissed=1;"); });
}

public sealed class SettingsStore(Database db) : ISettingsStore
{
    public Task<string?> GetAsync(string key) => db.ReadAsync(c => (string?)c.Scalar(null, "SELECT value FROM settings WHERE key=$k;", ("$k", key)));
    public Task SetAsync(string key, string value) => db.WriteAsync((c, tx) => { c.Exec(tx, "INSERT INTO settings(key,value) VALUES ($k,$v) ON CONFLICT(key) DO UPDATE SET value=$v;", ("$k", key), ("$v", value)); });
}
