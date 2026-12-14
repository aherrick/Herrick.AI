using System.Globalization;
using Microsoft.Data.Sqlite;

namespace Herrick.AI.Desktop.Data;

/// <summary>
/// Usage history in one SQLite file: a row for every attempt and for every allowance reading. Prompts, images and
/// answers are never stored. Times are UTC, in ISO 8601.
/// </summary>
sealed class UsageDb
{
    const string Schema = """
        PRAGMA journal_mode = WAL;
        CREATE TABLE IF NOT EXISTS attempts (
            at TEXT NOT NULL,
            request_id TEXT NOT NULL,
            connection TEXT NOT NULL,
            model TEXT,
            status TEXT NOT NULL,
            skipped INTEGER NOT NULL,
            metered INTEGER NOT NULL,
            elapsed_ms INTEGER,
            input_tokens INTEGER,
            output_tokens INTEGER,
            cached_input_tokens INTEGER,
            thinking_tokens INTEGER,
            cost_usd REAL,
            api_equivalent_usd REAL);
        CREATE INDEX IF NOT EXISTS attempts_at ON attempts (at);
        CREATE TABLE IF NOT EXISTS limits (
            checked_at TEXT NOT NULL,
            connection TEXT NOT NULL,
            name TEXT NOT NULL,
            remaining REAL NOT NULL,
            unit TEXT NOT NULL,
            resets_at TEXT,
            PRIMARY KEY (connection, name, checked_at)) WITHOUT ROWID;
        CREATE INDEX IF NOT EXISTS limits_checked_at ON limits (checked_at);
        """;

    public sealed record Prompts(long Sent, long Answered);
    public sealed record ConnectionUsage(string Connection, long Answers, long Failures, long Skips, long? InputTokens,
        long? OutputTokens, double? CostUsd, double? ApiEquivalentUsd, double? AverageMs);
    /// <summary>One value for a connection in a period, named by its local start time.</summary>
    public sealed record Point(string Bucket, string Connection, double Value);

    readonly string connectionString;

    public UsageDb(string path)
    {
        connectionString = new SqliteConnectionStringBuilder { DataSource = path }.ToString();
        using var db = Open();
        Run(db, Schema);
    }

    /// <summary>Why the last save failed, until one succeeds.</summary>
    public string? Error { get; private set; }

    public void SaveAttempt(Attempt attempt) => Save(db => Run(db, """
        INSERT INTO attempts (at, request_id, connection, model, status, skipped, metered, elapsed_ms, input_tokens,
            output_tokens, cached_input_tokens, thinking_tokens, cost_usd, api_equivalent_usd)
        VALUES ($at, $request, $connection, $model, $status, $skipped, $metered, $elapsed, $input, $output, $cached,
            $thinking, $cost, $value)
        """,
        ("$at", Time(DateTimeOffset.UtcNow)), ("$request", attempt.RequestId), ("$connection", attempt.Id),
        ("$model", attempt.Model), ("$status", attempt.Status), ("$skipped", attempt.Skipped),
        ("$metered", attempt.Metered), ("$elapsed", attempt.ElapsedMilliseconds),
        ("$input", attempt.Usage?.InputTokens), ("$output", attempt.Usage?.OutputTokens),
        ("$cached", attempt.Usage?.CachedInputTokens), ("$thinking", attempt.Usage?.ThinkingTokens),
        ("$cost", (double?)attempt.Usage?.CostUsd), ("$value", (double?)attempt.Usage?.ApiEquivalentUsd)));

    /// <summary>Saves each reading once, however often the same one is seen.</summary>
    public void SaveLimits(IEnumerable<Availability> connections) => Save(db =>
    {
        using var transaction = db.BeginTransaction();
        foreach (var connection in connections)
            if (connection.CheckedAt is { } checkedAt)
                foreach (var limit in connection.Limits)
                    Run(db, "INSERT OR IGNORE INTO limits VALUES ($checked, $connection, $name, $remaining, $unit, $resets)",
                        ("$checked", Time(checkedAt)), ("$connection", connection.Route.Id), ("$name", limit.Name),
                        ("$remaining", limit.Remaining), ("$unit", limit.Unit.ToString()),
                        ("$resets", limit.ResetsAt is { } resets ? Time(resets) : null));
        transaction.Commit();
    });

    public Prompts CountPrompts(DateTimeOffset since) => Query("""
        SELECT COUNT(DISTINCT request_id), COUNT(DISTINCT CASE WHEN status = 'ok' THEN request_id END)
        FROM attempts WHERE at >= $since
        """, row => new Prompts(row.GetInt64(0), row.GetInt64(1)), ("$since", Time(since)))[0];

    public IReadOnlyList<ConnectionUsage> Usage(DateTimeOffset since) => Query("""
        SELECT connection, SUM(status = 'ok'), SUM(status <> 'ok' AND NOT skipped), SUM(skipped), SUM(input_tokens),
            SUM(output_tokens), SUM(cost_usd), SUM(api_equivalent_usd), AVG(CASE WHEN status = 'ok' THEN elapsed_ms END)
        FROM attempts WHERE at >= $since GROUP BY connection
        """, row => new ConnectionUsage(row.GetString(0), row.GetInt64(1), row.GetInt64(2), row.GetInt64(3),
            Long(row, 4), Long(row, 5), Double(row, 6), Double(row, 7), Double(row, 8)), ("$since", Time(since)));

    /// <summary>Answers per connection in each local hour or day.</summary>
    public IReadOnlyList<Point> Answers(DateTimeOffset since, bool hourly) => Query("""
        SELECT strftime($format, at, 'localtime') AS bucket, connection, COUNT(*)
        FROM attempts WHERE at >= $since AND status = 'ok' GROUP BY bucket, connection ORDER BY bucket
        """, row => new Point(row.GetString(0), row.GetString(1), row.GetInt64(2)),
        ("$format", hourly ? "%Y-%m-%dT%H" : "%Y-%m-%d"), ("$since", Time(since)));

    /// <summary>
    /// The percentage left in each connection's tightest plan window: every reading for a day, the lowest each hour
    /// for longer.
    /// </summary>
    public IReadOnlyList<Point> Allowance(DateTimeOffset since, bool hourly) => Query("""
        SELECT strftime($format, checked_at, 'localtime') AS bucket, connection, MIN(remaining)
        FROM limits WHERE checked_at >= $since AND unit = 'Percent' GROUP BY bucket, connection ORDER BY bucket
        """, row => new Point(row.GetString(0), row.GetString(1), row.GetDouble(2)),
        ("$format", hourly ? "%Y-%m-%dT%H:%M" : "%Y-%m-%dT%H"), ("$since", Time(since)));

    static string Time(DateTimeOffset time) =>
        time.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture);

    static long? Long(SqliteDataReader row, int column) => row.IsDBNull(column) ? null : row.GetInt64(column);
    static double? Double(SqliteDataReader row, int column) => row.IsDBNull(column) ? null : row.GetDouble(column);

    SqliteConnection Open()
    {
        var db = new SqliteConnection(connectionString);
        db.Open();
        return db;
    }

    // A failed save is shown on the dashboard. It must never fail the request that is being recorded.
    void Save(Action<SqliteConnection> write)
    {
        try
        {
            using var db = Open();
            write(db);
            Error = null;
        }
        catch (SqliteException e) { Error = "Could not save usage: " + e.Message; }
    }

    static SqliteCommand Command(SqliteConnection db, string sql, (string Name, object? Value)[] values)
    {
        var command = db.CreateCommand();
        command.CommandText = sql;
        foreach (var (name, value) in values) command.Parameters.AddWithValue(name, value ?? DBNull.Value);
        return command;
    }

    static void Run(SqliteConnection db, string sql, params (string Name, object? Value)[] values)
    {
        using var command = Command(db, sql, values);
        command.ExecuteNonQuery();
    }

    List<T> Query<T>(string sql, Func<SqliteDataReader, T> read, params (string Name, object? Value)[] values)
    {
        using var db = Open();
        using var command = Command(db, sql, values);
        using var reader = command.ExecuteReader();
        var rows = new List<T>();
        while (reader.Read()) rows.Add(read(reader));
        return rows;
    }
}
