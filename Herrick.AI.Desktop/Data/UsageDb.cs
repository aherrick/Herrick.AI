using System.Globalization;
using Microsoft.Data.Sqlite;

namespace Herrick.AI.Desktop.Data;

/// <summary>
/// Usage history in one SQLite file: a row for every attempt, with the app that asked, and for every allowance
/// reading. Also the coding sessions you're done with and those you pinned. Prompts, images and answers are never stored.
/// Times are UTC, in ISO 8601.
/// </summary>
sealed class UsageDb
{
    const string Schema = """
        PRAGMA journal_mode = WAL;
        CREATE TABLE IF NOT EXISTS attempts (
            at TEXT NOT NULL,
            request_id TEXT NOT NULL,
            app TEXT,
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
        CREATE TABLE IF NOT EXISTS done_sessions (
            id TEXT NOT NULL PRIMARY KEY,
            at TEXT NOT NULL) WITHOUT ROWID;
        CREATE TABLE IF NOT EXISTS pinned_sessions (
            id TEXT NOT NULL PRIMARY KEY) WITHOUT ROWID;
        """;

    public sealed record ConnectionUsage(string Connection, long Answers, long Failures, long Skips, long? InputTokens,
        long? OutputTokens, double? CostUsd, double? ApiEquivalentUsd, double? AverageMs);
    /// <summary>What one app asked for. App is null for requests that didn't name their app.</summary>
    public sealed record AppUsage(string? App, long Prompts, long Answered, long? InputTokens, long? OutputTokens,
        double? CostUsd, double? ApiEquivalentUsd);
    /// <summary>One value for a connection in a period, named by its local start time.</summary>
    public sealed record Point(string Bucket, string Connection, double Value);
    /// <summary>The percentage left in one of a connection's plan windows, such as "5-hour", in a period.</summary>
    public sealed record Reading(string Bucket, string Connection, string Window, double Value);

    readonly string connectionString;

    public UsageDb(string path)
    {
        connectionString = new SqliteConnectionStringBuilder { DataSource = path }.ToString();
        using var db = Open();
        Run(db, Schema);
        // A database from before apps were recorded gets the column.
        if (Query("SELECT 1 FROM pragma_table_info('attempts') WHERE name = 'app'", _ => 1).Count == 0)
            Run(db, "ALTER TABLE attempts ADD COLUMN app TEXT");
        var version = Query("PRAGMA user_version", row => row.GetInt64(0))[0];
        // Herrick.AI 2 renamed the connections on this machine, so their history follows them. The pay-as-you-go
        // column keeps its old name, metered.
        if (version < 1)
        {
            using var transaction = db.BeginTransaction();
            foreach (var (old, renamed) in new[] { ("claude-local", "claude-cli"), ("openai-local", "openai-cli"),
                ("gemini-local", "gemini-cli"), ("grok-local", "grok-cli"), ("ollama-local", "ollama"),
                ("foundryLocal-local", "foundryLocal") })
                foreach (var table in new[] { "attempts", "limits" })
                    Run(db, $"UPDATE OR IGNORE {table} SET connection = $new WHERE connection = $old",
                        ("$new", renamed), ("$old", old));
            Run(db, "PRAGMA user_version = 1");
            transaction.Commit();
        }
        // Herrick.AI 2.0.11 names Claude Code's windows as every provider's are, so "five hour" is "5-hour" and
        // "seven day opus" is "7-day opus", and rounds what is left to two places. Older readings follow.
        if (version < 2)
        {
            using var transaction = db.BeginTransaction();
            Run(db, """
                UPDATE OR IGNORE limits SET name = '5-hour' || substr(name, 10) WHERE name LIKE 'five hour%';
                UPDATE OR IGNORE limits SET name = '7-day' || substr(name, 10) WHERE name LIKE 'seven day%';
                DELETE FROM limits WHERE name LIKE 'five hour%' OR name LIKE 'seven day%';
                UPDATE limits SET remaining = ROUND(remaining, 2) WHERE unit = 'Percent';
                PRAGMA user_version = 2;
                """);
            transaction.Commit();
        }
    }

    /// <summary>Why the last save or spending check failed, until a save succeeds.</summary>
    public string? Error { get; private set; }

    public void SaveAttempt(Attempt attempt, string? app) => Save(db => Run(db, """
        INSERT INTO attempts (at, request_id, app, connection, model, status, skipped, metered, elapsed_ms, input_tokens,
            output_tokens, cached_input_tokens, thinking_tokens, cost_usd, api_equivalent_usd)
        VALUES ($at, $request, $app, $connection, $model, $status, $skipped, $metered, $elapsed, $input, $output, $cached,
            $thinking, $cost, $value)
        """,
        ("$at", Time(DateTimeOffset.UtcNow)), ("$request", attempt.RequestId), ("$app", app), ("$connection", attempt.Id),
        ("$model", attempt.Model), ("$status", attempt.Status), ("$skipped", attempt.Skipped),
        ("$metered", attempt.PayAsYouGo), ("$elapsed", attempt.ElapsedMilliseconds),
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

    public void SaveDone(IEnumerable<string> sessions, bool on) => Save(db =>
    {
        using var transaction = db.BeginTransaction();
        foreach (var session in sessions)
            Run(db, on
                ? "INSERT OR REPLACE INTO done_sessions VALUES ($id, $at)"
                : "DELETE FROM done_sessions WHERE id = $id", ("$id", session), ("$at", Time(DateTimeOffset.UtcNow)));
        transaction.Commit();
    });

    /// <summary>The coding sessions you're done with, and since when.</summary>
    public Dictionary<string, DateTimeOffset> DoneSessions() => Query("SELECT id, at FROM done_sessions",
        row => KeyValuePair.Create(row.GetString(0), row.GetDateTimeOffset(1))).ToDictionary();

    public void SavePin(string session, bool on) => Save(db => Run(db, on
        ? "INSERT OR IGNORE INTO pinned_sessions VALUES ($id)"
        : "DELETE FROM pinned_sessions WHERE id = $id", ("$id", session)));

    /// <summary>The coding sessions you pinned.</summary>
    public IReadOnlyCollection<string> PinnedSessions() => Query("SELECT id FROM pinned_sessions", row => row.GetString(0));

    public IReadOnlyList<ConnectionUsage> Usage(DateTimeOffset since) => Query("""
        SELECT connection, SUM(status = 'ok'), SUM(status <> 'ok' AND NOT skipped), SUM(skipped), SUM(input_tokens),
            SUM(output_tokens), SUM(cost_usd), SUM(api_equivalent_usd), AVG(CASE WHEN status = 'ok' THEN elapsed_ms END)
        FROM attempts WHERE at >= $since GROUP BY connection
        """, row => new ConnectionUsage(row.GetString(0), row.GetInt64(1), row.GetInt64(2), row.GetInt64(3),
            Long(row, 4), Long(row, 5), Double(row, 6), Double(row, 7), Double(row, 8)), ("$since", Time(since)));

    /// <summary>Prompts, tokens and costs for each app, the busiest first. Failed attempts count, as their tokens can be billed.</summary>
    public IReadOnlyList<AppUsage> Apps(DateTimeOffset since) => Query("""
        SELECT app, COUNT(DISTINCT request_id), COUNT(DISTINCT CASE WHEN status = 'ok' THEN request_id END),
            SUM(input_tokens), SUM(output_tokens), SUM(cost_usd), SUM(api_equivalent_usd)
        FROM attempts WHERE at >= $since GROUP BY app ORDER BY COUNT(DISTINCT request_id) DESC
        """, row => new AppUsage(row.IsDBNull(0) ? null : row.GetString(0), row.GetInt64(1), row.GetInt64(2), Long(row, 3),
            Long(row, 4), Double(row, 5), Double(row, 6)), ("$since", Time(since)));

    /// <summary>
    /// What a connection has spent since its budget month began, on its budgetResetsOn day, from the costs recorded
    /// here. If the records can't be read, the answer is too much to spend, so a connection with a budget waits.
    /// </summary>
    public decimal SpentThisMonth(Route route)
    {
        try
        {
            return (decimal)Query("""
                SELECT IFNULL(SUM(cost_usd), 0) FROM attempts WHERE connection = $connection AND at >= $since
                """, row => row.GetDouble(0), ("$connection", route.Id), ("$since", Time(route.BudgetMonthStart())))[0];
        }
        catch (SqliteException e)
        {
            Error = "Could not read spending: " + e.Message;
            return decimal.MaxValue;
        }
    }

    /// <summary>Answers per connection in each local hour or day.</summary>
    public IReadOnlyList<Point> Answers(DateTimeOffset since, bool hourly) => Query("""
        SELECT strftime($format, at, 'localtime') AS bucket, connection, COUNT(*)
        FROM attempts WHERE at >= $since AND status = 'ok' GROUP BY bucket, connection ORDER BY bucket
        """, row => new Point(row.GetString(0), row.GetString(1), row.GetInt64(2)),
        ("$format", hourly ? "%Y-%m-%dT%H" : "%Y-%m-%d"), ("$since", Time(since)));

    /// <summary>
    /// The percentage left in each of each connection's plan windows: every reading for a day, the lowest each hour
    /// for longer.
    /// </summary>
    public IReadOnlyList<Reading> Allowance(DateTimeOffset since, bool hourly) => Query("""
        SELECT strftime($format, checked_at, 'localtime') AS bucket, connection, name, MIN(remaining)
        FROM limits WHERE checked_at >= $since AND unit = 'Percent' GROUP BY bucket, connection, name ORDER BY bucket
        """, row => new Reading(row.GetString(0), row.GetString(1), row.GetString(2), row.GetDouble(3)),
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
