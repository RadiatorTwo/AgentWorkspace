using Microsoft.Data.Sqlite;

namespace AgentWorkspace.Persistence;

internal static class Migrations
{
    // Append only. Never edit a shipped migration.
    private static readonly string[] Scripts =
    [
        """
        CREATE TABLE projects (id TEXT PRIMARY KEY, name TEXT NOT NULL, primary_directory TEXT NOT NULL, grp TEXT NOT NULL DEFAULT '',
            instructions TEXT NOT NULL DEFAULT '', team_id TEXT, created_at INTEGER NOT NULL, last_opened_at INTEGER NOT NULL);
        CREATE TABLE project_directories (project_id TEXT NOT NULL REFERENCES projects(id) ON DELETE CASCADE, path TEXT NOT NULL, ordinal INTEGER NOT NULL,
            PRIMARY KEY (project_id, path));
        CREATE TABLE providers (id TEXT PRIMARY KEY, executable_path TEXT NOT NULL DEFAULT '', settings_json TEXT NOT NULL DEFAULT '{}');
        CREATE TABLE agents (id TEXT PRIMARY KEY, name TEXT NOT NULL, provider_id TEXT NOT NULL, model TEXT NOT NULL DEFAULT '', effort TEXT NOT NULL DEFAULT '',
            model_preference TEXT NOT NULL DEFAULT '', role_type TEXT NOT NULL, prompt TEXT NOT NULL DEFAULT '', permissions_json TEXT NOT NULL,
            max_concurrency INTEGER NOT NULL DEFAULT 1, project_id TEXT REFERENCES projects(id) ON DELETE CASCADE, template_id TEXT);
        CREATE TABLE teams (id TEXT PRIMARY KEY, name TEXT NOT NULL, coordinator_agent_id TEXT NOT NULL);
        CREATE TABLE team_members (team_id TEXT NOT NULL REFERENCES teams(id) ON DELETE CASCADE, agent_id TEXT NOT NULL, ordinal INTEGER NOT NULL,
            PRIMARY KEY (team_id, agent_id));
        CREATE TABLE sessions (id TEXT PRIMARY KEY, project_id TEXT NOT NULL REFERENCES projects(id) ON DELETE CASCADE, agent_id TEXT NOT NULL, provider_id TEXT NOT NULL,
            kind TEXT NOT NULL, title TEXT NOT NULL DEFAULT '', provider_session_id TEXT, parent_session_id TEXT, model TEXT NOT NULL DEFAULT '', effort TEXT NOT NULL DEFAULT '',
            created_at INTEGER NOT NULL, updated_at INTEGER NOT NULL);
        CREATE INDEX ix_sessions_project ON sessions(project_id, updated_at);
        CREATE TABLE agent_sessions (id INTEGER PRIMARY KEY AUTOINCREMENT, session_id TEXT NOT NULL REFERENCES sessions(id) ON DELETE CASCADE,
            provider_id TEXT NOT NULL, provider_session_id TEXT NOT NULL, created_at INTEGER NOT NULL);
        CREATE TABLE messages (id TEXT PRIMARY KEY, session_id TEXT NOT NULL REFERENCES sessions(id) ON DELETE CASCADE, role TEXT NOT NULL, kind TEXT NOT NULL,
            text TEXT NOT NULL, metadata_json TEXT, created_at INTEGER NOT NULL);
        CREATE INDEX ix_messages_session ON messages(session_id, created_at);
        CREATE TABLE workflows (id TEXT PRIMARY KEY, project_id TEXT NOT NULL REFERENCES projects(id) ON DELETE CASCADE, coordinator_session_id TEXT NOT NULL,
            team_id TEXT NOT NULL, state TEXT NOT NULL, completion_summary TEXT, stop_reason TEXT, budget_json TEXT NOT NULL,
            continuation_count INTEGER NOT NULL DEFAULT 0, non_progress_count INTEGER NOT NULL DEFAULT 0, created_at INTEGER NOT NULL, updated_at INTEGER NOT NULL);
        CREATE INDEX ix_workflows_session ON workflows(coordinator_session_id);
        CREATE TABLE tasks (id TEXT PRIMARY KEY, workflow_id TEXT NOT NULL REFERENCES workflows(id) ON DELETE CASCADE, project_id TEXT NOT NULL, agent_id TEXT NOT NULL,
            title TEXT NOT NULL, instructions TEXT NOT NULL, working_directory TEXT NOT NULL, state TEXT NOT NULL, priority INTEGER NOT NULL DEFAULT 0,
            intent TEXT NOT NULL, requires_stable_snapshot INTEGER NOT NULL DEFAULT 0, is_review INTEGER NOT NULL DEFAULT 0, review_of_task_id TEXT,
            file_scope_json TEXT NOT NULL DEFAULT '[]', completion_criteria TEXT NOT NULL DEFAULT '', idempotency_key TEXT, fingerprint TEXT NOT NULL,
            worker_session_id TEXT, state_reason TEXT, attempt_count INTEGER NOT NULL DEFAULT 0,
            created_at INTEGER NOT NULL, updated_at INTEGER NOT NULL, started_at INTEGER, finished_at INTEGER);
        CREATE INDEX ix_tasks_workflow ON tasks(workflow_id);
        CREATE INDEX ix_tasks_state ON tasks(state);
        CREATE UNIQUE INDEX ux_tasks_idem ON tasks(workflow_id, idempotency_key) WHERE idempotency_key IS NOT NULL;
        CREATE TABLE task_dependencies (task_id TEXT NOT NULL REFERENCES tasks(id) ON DELETE CASCADE, depends_on_task_id TEXT NOT NULL REFERENCES tasks(id) ON DELETE CASCADE,
            PRIMARY KEY (task_id, depends_on_task_id));
        CREATE TABLE task_transitions (id INTEGER PRIMARY KEY AUTOINCREMENT, task_id TEXT NOT NULL REFERENCES tasks(id) ON DELETE CASCADE,
            from_state TEXT NOT NULL, to_state TEXT NOT NULL, reason TEXT, at INTEGER NOT NULL);
        CREATE INDEX ix_transitions_task ON task_transitions(task_id);
        CREATE TABLE task_attempts (id TEXT PRIMARY KEY, task_id TEXT NOT NULL REFERENCES tasks(id) ON DELETE CASCADE, number INTEGER NOT NULL, state TEXT NOT NULL,
            local_session_id TEXT, provider_session_id TEXT, process_id INTEGER, process_start_time INTEGER, error TEXT, started_at INTEGER NOT NULL, finished_at INTEGER);
        CREATE INDEX ix_attempts_task ON task_attempts(task_id);
        CREATE TABLE task_results (attempt_id TEXT PRIMARY KEY REFERENCES task_attempts(id) ON DELETE CASCADE, task_id TEXT NOT NULL REFERENCES tasks(id) ON DELETE CASCADE,
            status TEXT NOT NULL, json TEXT NOT NULL, created_at INTEGER NOT NULL);
        CREATE TABLE deliveries (id TEXT PRIMARY KEY, workflow_id TEXT NOT NULL REFERENCES workflows(id) ON DELETE CASCADE, task_id TEXT NOT NULL, attempt_id TEXT NOT NULL,
            state TEXT NOT NULL, channel TEXT, created_at INTEGER NOT NULL, delivered_at INTEGER, UNIQUE (task_id, attempt_id));
        CREATE INDEX ix_deliveries_workflow ON deliveries(workflow_id, state);
        CREATE TABLE user_inputs (id TEXT PRIMARY KEY, workflow_id TEXT NOT NULL REFERENCES workflows(id) ON DELETE CASCADE, question TEXT NOT NULL,
            options_json TEXT NOT NULL DEFAULT '[]', state TEXT NOT NULL, answer TEXT, delivered INTEGER NOT NULL DEFAULT 0, created_at INTEGER NOT NULL);
        CREATE TABLE events (id INTEGER PRIMARY KEY AUTOINCREMENT, session_id TEXT NOT NULL, task_id TEXT, type TEXT NOT NULL, payload TEXT NOT NULL, at INTEGER NOT NULL);
        CREATE INDEX ix_events_session ON events(session_id, id);
        CREATE TABLE approvals (id TEXT PRIMARY KEY, session_id TEXT NOT NULL, task_id TEXT, agent_name TEXT, category TEXT NOT NULL, tool_name TEXT NOT NULL,
            summary TEXT NOT NULL, detail_json TEXT NOT NULL, provider_request_id TEXT NOT NULL, state TEXT NOT NULL, created_at INTEGER NOT NULL, resolved_at INTEGER);
        CREATE INDEX ix_approvals_state ON approvals(state);
        CREATE TABLE usage (id INTEGER PRIMARY KEY AUTOINCREMENT, session_id TEXT NOT NULL, provider_id TEXT NOT NULL, input_tokens INTEGER NOT NULL,
            output_tokens INTEGER NOT NULL, cached_input_tokens INTEGER NOT NULL, cost_usd REAL, raw_json TEXT NOT NULL, at INTEGER NOT NULL);
        CREATE TABLE notifications (id TEXT PRIMARY KEY, severity TEXT NOT NULL, title TEXT NOT NULL, detail TEXT NOT NULL, source TEXT NOT NULL,
            count INTEGER NOT NULL, dismissed INTEGER NOT NULL DEFAULT 0, first_at INTEGER NOT NULL, last_at INTEGER NOT NULL);
        CREATE TABLE settings (key TEXT PRIMARY KEY, value TEXT NOT NULL);
        """,
        """
        ALTER TABLE agents ADD COLUMN fallbacks_json TEXT NOT NULL DEFAULT '[]';
        ALTER TABLE tasks ADD COLUMN limit_restarts INTEGER NOT NULL DEFAULT 0;
        ALTER TABLE tasks ADD COLUMN continues_task_id TEXT;
        ALTER TABLE task_attempts ADD COLUMN limit_cut INTEGER NOT NULL DEFAULT 0;
        ALTER TABLE task_attempts ADD COLUMN observed_json TEXT NOT NULL DEFAULT '[]';
        """,
        """
        ALTER TABLE agents ADD COLUMN priority TEXT NOT NULL DEFAULT 'Normal';
        ALTER TABLE agents ADD COLUMN background INTEGER NOT NULL DEFAULT 0;
        ALTER TABLE agents ADD COLUMN enabled INTEGER NOT NULL DEFAULT 1;
        ALTER TABLE tasks ADD COLUMN exclusive INTEGER NOT NULL DEFAULT 0;
        """,
    ];

    public static void Apply(SqliteConnection c, int upTo = int.MaxValue)
    {
        c.Exec(null, "CREATE TABLE IF NOT EXISTS schema_migrations (version INTEGER PRIMARY KEY, applied_at INTEGER NOT NULL);");
        var current = Convert.ToInt32(c.Scalar(null, "SELECT COALESCE(MAX(version), 0) FROM schema_migrations;") ?? 0);
        for (var v = current; v < Math.Min(upTo, Scripts.Length); v++)
        {
            using var tx = c.BeginTransaction();
            c.Exec(tx, Scripts[v]);
            c.Exec(tx, "INSERT INTO schema_migrations(version, applied_at) VALUES ($v, $t);", ("$v", v + 1), ("$t", DateTimeOffset.UtcNow.UtcTicks));
            tx.Commit();
        }
    }

    public static int LatestVersion => Scripts.Length;
}
