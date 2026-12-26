using System.Threading.Channels;
using Microsoft.Data.Sqlite;

namespace AgentWorkspace.Persistence;

/// <summary>
/// SQLite access with WAL and foreign keys. All writes are serialized through one background writer and
/// batched into explicit transactions (savepoint per operation). Reads use separate pooled connections.
/// </summary>
public sealed class Database : IAsyncDisposable
{
    private sealed record WriteOp(Func<SqliteConnection, SqliteTransaction, object?> Work, TaskCompletionSource<object?>? Completion);

    private readonly string _connectionString;
    private readonly Channel<WriteOp> _queue = Channel.CreateUnbounded<WriteOp>(new UnboundedChannelOptions { SingleReader = true });
    private SqliteConnection? _writer;
    private Task? _loop;
    public string Path { get; }

    public Database(string path)
    {
        Path = path;
        _connectionString = new SqliteConnectionStringBuilder { DataSource = path, ForeignKeys = true, Pooling = true, DefaultTimeout = 30 }.ToString();
    }

    public async Task InitializeAsync()
    {
        var dir = System.IO.Path.GetDirectoryName(Path);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        _writer = new SqliteConnection(_connectionString);
        await _writer.OpenAsync().ConfigureAwait(false);
        _writer.Exec(null, "PRAGMA journal_mode=WAL;");
        _writer.Exec(null, "PRAGMA synchronous=NORMAL;");
        _writer.Exec(null, "PRAGMA foreign_keys=ON;");
        _writer.Exec(null, "PRAGMA busy_timeout=30000;");
        Migrations.Apply(_writer);
        _loop = Task.Run(WriterLoopAsync);
    }

    private SqliteConnection OpenReader()
    {
        var c = new SqliteConnection(_connectionString);
        c.Open();
        c.Exec(null, "PRAGMA foreign_keys=ON; PRAGMA busy_timeout=30000;");
        return c;
    }

    public Task<T> ReadAsync<T>(Func<SqliteConnection, T> work) => Task.Run(() => { using var c = OpenReader(); return work(c); });

    public async Task<T> WriteAsync<T>(Func<SqliteConnection, SqliteTransaction, T> work)
    {
        var tcs = new TaskCompletionSource<object?>(TaskCreationOptions.RunContinuationsAsynchronously);
        if (!_queue.Writer.TryWrite(new WriteOp((c, t) => work(c, t), tcs))) throw new ObjectDisposedException(nameof(Database));
        return (T)(await tcs.Task.ConfigureAwait(false))!;
    }

    public Task WriteAsync(Action<SqliteConnection, SqliteTransaction> work) => WriteAsync<object?>((c, t) => { work(c, t); return null; })!;

    /// <summary>Fire-and-forget write for high-volume data (events). Failures are swallowed after logging to stderr.</summary>
    public void Enqueue(Action<SqliteConnection, SqliteTransaction> work) => _queue.Writer.TryWrite(new WriteOp((c, t) => { work(c, t); return null; }, null));

    /// <summary>Completes when everything queued before this call has been committed.</summary>
    public Task FlushAsync() => WriteAsync((_, _) => { });

    private async Task WriterLoopAsync()
    {
        var batch = new List<WriteOp>(256);
        var results = new List<(WriteOp Op, object? Result, Exception? Error)>(256);
        while (await _queue.Reader.WaitToReadAsync().ConfigureAwait(false))
        {
            batch.Clear(); results.Clear();
            while (batch.Count < 512 && _queue.Reader.TryRead(out var op)) batch.Add(op);
            try
            {
                using var tx = _writer!.BeginTransaction();
                foreach (var op in batch)
                {
                    _writer.Exec(tx, "SAVEPOINT op;");
                    try { var r = op.Work(_writer, tx); _writer.Exec(tx, "RELEASE op;"); results.Add((op, r, null)); }
                    catch (Exception ex) { _writer.Exec(tx, "ROLLBACK TO op; RELEASE op;"); results.Add((op, null, ex)); }
                }
                tx.Commit();
            }
            catch (Exception ex)
            {
                foreach (var op in batch) op.Completion?.TrySetException(ex);
                continue;
            }
            foreach (var (op, r, err) in results)
            {
                if (err != null) { if (op.Completion != null) op.Completion.TrySetException(err); else Console.Error.WriteLine("db write failed: " + err.Message); }
                else op.Completion?.TrySetResult(r);
            }
        }
    }

    private int _disposed;
    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        _queue.Writer.TryComplete();
        if (_loop != null) await _loop.ConfigureAwait(false);
        if (_writer != null)
        {
            try { _writer.Exec(null, "PRAGMA wal_checkpoint(TRUNCATE);"); } catch (SqliteException) { }
            await _writer.DisposeAsync().ConfigureAwait(false);
        }
        SqliteConnection.ClearAllPools();
    }
}

internal static class SqlExtensions
{
    public static int Exec(this SqliteConnection c, SqliteTransaction? tx, string sql, params (string Name, object? Value)[] ps)
    {
        using var cmd = c.CreateCommand();
        cmd.CommandText = sql; cmd.Transaction = tx;
        foreach (var (n, v) in ps) cmd.Parameters.AddWithValue(n, v ?? DBNull.Value);
        return cmd.ExecuteNonQuery();
    }

    public static List<T> Query<T>(this SqliteConnection c, SqliteTransaction? tx, string sql, Func<SqliteDataReader, T> map, params (string Name, object? Value)[] ps)
    {
        using var cmd = c.CreateCommand();
        cmd.CommandText = sql; cmd.Transaction = tx;
        foreach (var (n, v) in ps) cmd.Parameters.AddWithValue(n, v ?? DBNull.Value);
        using var r = cmd.ExecuteReader();
        var list = new List<T>();
        while (r.Read()) list.Add(map(r));
        return list;
    }

    public static object? Scalar(this SqliteConnection c, SqliteTransaction? tx, string sql, params (string Name, object? Value)[] ps)
    {
        using var cmd = c.CreateCommand();
        cmd.CommandText = sql; cmd.Transaction = tx;
        foreach (var (n, v) in ps) cmd.Parameters.AddWithValue(n, v ?? DBNull.Value);
        var v2 = cmd.ExecuteScalar();
        return v2 is DBNull ? null : v2;
    }

    public static string? Str(this SqliteDataReader r, string name) { var i = r.GetOrdinal(name); return r.IsDBNull(i) ? null : r.GetString(i); }
    public static string S(this SqliteDataReader r, string name) => r.Str(name) ?? "";
    public static int I(this SqliteDataReader r, string name) => r.GetInt32(r.GetOrdinal(name));
    public static int? NI(this SqliteDataReader r, string name) { var i = r.GetOrdinal(name); return r.IsDBNull(i) ? null : r.GetInt32(i); }
    public static bool B(this SqliteDataReader r, string name) => r.GetInt64(r.GetOrdinal(name)) != 0;
    public static DateTimeOffset T(this SqliteDataReader r, string name) => new(r.GetInt64(r.GetOrdinal(name)), TimeSpan.Zero);
    public static DateTimeOffset? NT(this SqliteDataReader r, string name) { var i = r.GetOrdinal(name); return r.IsDBNull(i) ? null : new DateTimeOffset(r.GetInt64(i), TimeSpan.Zero); }
    public static E En<E>(this SqliteDataReader r, string name) where E : struct, Enum => Enum.Parse<E>(r.S(name));
    public static long Ticks(this DateTimeOffset t) => t.UtcTicks;
    public static object? Ticks(this DateTimeOffset? t) => t?.UtcTicks;
}
