using System.Globalization;
using Microsoft.Data.Sqlite;

namespace Herrick.AI.Desktop.Data;

/// <summary>
/// Usage history in one SQLite file: a row for every attempt, with the app that asked, and for every allowance
/// reading. Prompts, images and answers are never stored. Times are UTC, in ISO 8601.
/// </summary>
sealed class UsageDb
{
    // spent_elsewhere holds what a connection spent in a month that isn't in attempts, such as on another computer.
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
        CREATE TABLE IF NOT EXISTS spent_elsewhere (
            month TEXT NOT NULL,
            connection TEXT NOT NULL,
            dollars REAL NOT NULL,
            PRIMARY KEY (month, connection)) WITHOUT ROWID;
        """;

    public sealed record Prompts(long Sent, long Answered);
    public sealed record ConnectionUsage(string Connection, long Answers, long Failures, long Skips, long? InputTokens,
        long? OutputTokens, double? CostUsd, double? ApiEquivalentUsd, double? AverageMs);
    /// <summary>What one app asked for. App is null for requests that didn't name their app.</summary>
    public sealed record AppUsage(string? App, long Prompts, long Answered, long? InputTokens, long? OutputTokens,
        double? CostUsd, double? ApiEquivalentUsd);
    /// <summary>One value for a connection in a period, named by its local start time.</summary>
    public sealed record Point(string Bucket, string Connection, double Value);

    readonly string connectionString;

    public UsageDb(string path)
    {
        connectionString = new SqliteConnectionStringBuilder { DataSource = path }.ToString();
        using var db = Open();
        Run(db, Schema);
        // A database from before apps were recorded gets the column.
        if (Query("SELECT 1 FROM pragma_table_info('attempts') WHERE name = 'app'", _ => 1).Count == 0)
            Run(db, "ALTER TABLE attempts ADD COLUMN app TEXT");
        // Herrick.AI 2 renamed the connections on this machine, so their history follows them. The pay-as-you-go
        // column keeps its old name, metered.
        if (Query("PRAGMA user_version", row => row.GetInt64(0))[0] < 1)
        {
            using var transaction = db.BeginTransaction();
            foreach (var (old, renamed) in new[] { ("claude-local", "claude-cli"), ("openai-local", "openai-cli"),
                ("gemini-local", "gemini-cli"), ("grok-local", "grok-cli"), ("ollama-local", "ollama"),
                ("foundryLocal-local", "foundryLocal") })
                foreach (var table in new[] { "attempts", "limits", "spent_elsewhere" })
                    Run(db, $"UPDATE OR IGNORE {table} SET connection = $new WHERE connection = $old",
                        ("$new", renamed), ("$old", old));
            Run(db, "PRAGMA user_version = 1");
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

    /// <summary>Prompts, tokens and costs for each app, the busiest first. Failed attempts count, as their tokens can be billed.</summary>
    public IReadOnlyList<AppUsage> Apps(DateTimeOffset since) => Query("""
        SELECT app, COUNT(DISTINCT request_id), COUNT(DISTINCT CASE WHEN status = 'ok' THEN request_id END),
            SUM(input_tokens), SUM(output_tokens), SUM(cost_usd), SUM(api_equivalent_usd)
        FROM attempts WHERE at >= $since GROUP BY app ORDER BY COUNT(DISTINCT request_id) DESC
        """, row => new AppUsage(row.IsDBNull(0) ? null : row.GetString(0), row.GetInt64(1), row.GetInt64(2), Long(row, 3),
            Long(row, 4), Double(row, 5), Double(row, 6)), ("$since", Time(since)));

    /// <summary>
    /// What a connection has spent this calendar month: the costs recorded here, and what was spent elsewhere. If the
    /// records can't be read, the answer is too much to spend, so a connection with a budget waits.
    /// </summary>
    public decimal SpentThisMonth(string connection)
    {
        try
        {
            return (decimal)Query("""
                SELECT IFNULL((SELECT SUM(cost_usd) FROM attempts WHERE connection = $connection AND at >= $since), 0)
                    + IFNULL((SELECT dollars FROM spent_elsewhere WHERE month = $month AND connection = $connection), 0)
                """, row => row.GetDouble(0), ("$connection", connection), ("$since", Time(MonthStart)), ("$month", Month))[0];
        }
        catch (SqliteException e)
        {
            Error = "Could not read spending: " + e.Message;
            return decimal.MaxValue;
        }
    }

    /// <summary>Sets what a connection spent this month in all, as its provider's billing shows it.</summary>
    public void SetSpentThisMonth(string connection, decimal total) => Save(db => Run(db, """
        INSERT OR REPLACE INTO spent_elsewhere VALUES ($month, $connection,
            $total - IFNULL((SELECT SUM(cost_usd) FROM attempts WHERE connection = $connection AND at >= $since), 0))
        """, ("$month", Month), ("$connection", connection), ("$total", (double)total), ("$since", Time(MonthStart))));

    // Budgets follow the local calendar month.
    static DateTimeOffset MonthStart => new(new DateTime(DateTime.Now.Year, DateTime.Now.Month, 1));
    static string Month => DateTime.Now.ToString("yyyy-MM", CultureInfo.InvariantCulture);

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
