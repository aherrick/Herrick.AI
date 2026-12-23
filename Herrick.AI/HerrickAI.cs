using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text.Json;
using Herrick.AI.Providers;
using Json.Schema;

namespace Herrick.AI;

/// <summary>
/// Sends each prompt to the first configured connection that can take it, and moves on when one is unavailable or
/// fails. Plans and local models go first, in the order of your settings. Anything pay-as-you-go goes last, again in
/// your order, within any monthly budget: every API in your settings, and a plan's paid overage only with
/// allowPayAsYouGo. Create one and keep it: it remembers cooldowns and allowances for its lifetime. Prompts never
/// share history.
/// </summary>
/// <remarks>
/// Allowances are known in two ways. Codex, Copilot, Gemini CLI and Grok CLI can be checked for free, so a reading
/// older than a minute is refreshed before they are tried. Everything else reports what is left in its answers and
/// errors, such as rate-limit headers. Either way, an exhausted connection, or a plan down to its reserve, waits until
/// its reported reset. Nothing is estimated.
/// </remarks>
public sealed class HerrickAI
{
    // A free check starts a CLI, so a reading is reused for this long unless a reported reset passes first.
    static readonly TimeSpan QuotaCacheTime = TimeSpan.FromSeconds(60);
    static readonly TimeSpan QuotaCheckTimeout = TimeSpan.FromSeconds(8);
    static readonly HttpClient SharedHttp = new(new SocketsHttpHandler
    {
        AllowAutoRedirect = false, UseCookies = false, PooledConnectionLifetime = TimeSpan.FromMinutes(5)
    }) { Timeout = Timeout.InfiniteTimeSpan };

    readonly Settings settings;
    readonly Connection[] connections;
    // Every connection this client and those made With it have set up, so one set up the same way is shared.
    readonly ConcurrentDictionary<Route, Connection> pool;
    readonly HttpClient http;
    readonly TextLog? file;

    /// <summary>Uses ai.json from the working directory, beside the app, or Herrick.AI.Desktop's folder.</summary>
    public HerrickAI() : this(Settings.Load()) { }

    /// <summary>Uses these settings. Pass an <see cref="HttpClient"/> only to route API calls through your own.</summary>
    public HerrickAI(Settings settings, HttpClient? http = null) : this(settings, http ?? SharedHttp, new()) { }

    HerrickAI(Settings settings, HttpClient http, ConcurrentDictionary<Route, Connection> pool)
    {
        ArgumentNullException.ThrowIfNull(settings);
        this.settings = settings;
        this.pool = pool;
        connections = [.. settings.Routes().Select(route => pool.GetOrAdd(route, r => new Connection(Provider.Create(r))))];
        this.http = http;
        FetchQuota = settings.FetchQuota;
        if (settings.LogToFile) file = new TextLog(Variables.Expand(settings.LogDirectory), () => Now);
    }

    /// <summary>
    /// A client for other settings, with this one's callbacks, that shares what this one learns about each connection
    /// set up the same way in both, such as an allowance used up until its reset. Herrick.AI.Desktop answers an app
    /// that sends its own settings with one of these.
    /// </summary>
    public HerrickAI With(Settings settings) => new(settings, http, pool)
    {
        Clock = Clock, CanUse = CanUse, SpentThisMonth = SpentThisMonth, OnAttemptStarting = OnAttemptStarting,
        OnAttempt = OnAttempt, WaitForAvailability = WaitForAvailability
    };

    /// <summary>Your own check before each attempt. Return false to skip that route.</summary>
    public Func<Route, bool>? CanUse { get; set; }
    /// <summary>
    /// What a connection has spent since its budget month began, in US dollars, for its monthlyBudget: since
    /// <see cref="Route.BudgetMonthStart"/>, local midnight on its budgetResetsOn day. Herrick.AI keeps no records, so
    /// a connection with a budget is used only when this is set. Herrick.AI.Desktop sets it.
    /// </summary>
    public Func<Route, decimal>? SpentThisMonth { get; set; }
    /// <summary>Called just before a connection is sent a prompt.</summary>
    public Action<Route>? OnAttemptStarting { get; set; }
    /// <summary>Called for every skip, failure and answer.</summary>
    public Action<Attempt>? OnAttempt { get; set; }
    /// <summary>Read free allowances before trying a connection. Starts from settings.</summary>
    public bool FetchQuota { get; set; }
    /// <summary>
    /// When no connection can be tried, as when every allowance is used up, wait until the first one can, and send the
    /// prompt then, instead of throwing <see cref="UnavailableException"/>. It still throws when a connection was
    /// tried and failed, or when none says when it can be tried again. Off by default. Cancel to stop waiting.
    /// </summary>
    public bool WaitForAvailability { get; set; }
    /// <summary>The clock for cooldowns and resets. Replace it only in tests.</summary>
    public TimeProvider Clock { get; init; } = TimeProvider.System;
    /// <summary>Today's diagnostic log, when logToFile is on.</summary>
    public string? LogPath => file?.PathToday;
    /// <summary>Why the diagnostic log could not be written, if it could not.</summary>
    public string? LogError => file?.Error;

    DateTimeOffset Now => Clock.GetUtcNow();
    DateTimeOffset Later => Now.AddSeconds(settings.CooldownSeconds);

    /// <summary>Sends a prompt to the first connection that can answer it.</summary>
    /// <exception cref="UnavailableException">No connection answered. Its attempts say why.</exception>
    public Task<Result> QueryAsync(string prompt, CancellationToken ct = default) =>
        SendAsync(Prompt.From(prompt), null, null, ct);

    /// <summary>Sends a prompt followed by images (JPEG, PNG or WebP files) to the first connection that can answer it.</summary>
    /// <exception cref="UnavailableException">No connection answered. Its attempts say why.</exception>
    public Task<Result> QueryAsync(string prompt, IEnumerable<string> images, CancellationToken ct = default) =>
        SendAsync(Prompt.From(prompt, images), null, null, ct);

    /// <summary>
    /// Sends text and images in your order, with any instructions and JSON schema, to the first connection that can
    /// answer it. With a schema, only an answer that matches it comes back.
    /// </summary>
    /// <exception cref="UnavailableException">No connection answered. Its attempts say why.</exception>
    public Task<Result> QueryAsync(Prompt prompt, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(prompt);
        return SendAsync(prompt, prompt.Schema is { } schema ? Contract(schema) : null, null, ct);
    }

    /// <summary>
    /// Sends a prompt to the first connection that can answer it, and returns the answer as it is written. A connection
    /// that can't stream, such as Codex, gives its answer in one piece.
    /// </summary>
    public ResultStream StreamAsync(string prompt, CancellationToken ct = default) => Stream(Prompt.From(prompt), ct);

    /// <summary>Sends a prompt followed by images, and returns the answer as it is written.</summary>
    public ResultStream StreamAsync(string prompt, IEnumerable<string> images, CancellationToken ct = default) =>
        Stream(Prompt.From(prompt, images), ct);

    /// <summary>
    /// Sends text and images in your order, with any instructions, and returns the answer as it is written. A JSON
    /// answer must be read whole, so leave the schema out.
    /// </summary>
    public ResultStream StreamAsync(Prompt prompt, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(prompt);
        return Stream(prompt, ct);
    }

    ResultStream Stream(Prompt prompt, CancellationToken ct)
    {
        Validate(prompt);
        if (prompt.Schema != null) throw new ArgumentException("A JSON answer must be read whole: use QueryAsync for one.");
        return new((write, token) => SendAsync(prompt, null, write, token), ct);
    }

    /// <summary>Asks for a <typeparamref name="T"/>: its JSON schema is sent where supported, and the answer validated.</summary>
    /// <exception cref="UnavailableException">No connection answered. Its attempts say why.</exception>
    public Task<Result<T>> QueryAsync<T>(string prompt, CancellationToken ct = default) =>
        QueryAsync<T>(Prompt.From(prompt), ct);

    /// <summary>Asks for a <typeparamref name="T"/> about a prompt followed by images.</summary>
    /// <exception cref="UnavailableException">No connection answered. Its attempts say why.</exception>
    public Task<Result<T>> QueryAsync<T>(string prompt, IEnumerable<string> images, CancellationToken ct = default) =>
        QueryAsync<T>(Prompt.From(prompt, images), ct);

    /// <summary>Asks for a <typeparamref name="T"/> about text and images in your order. Leave the prompt's schema out.</summary>
    /// <exception cref="UnavailableException">No connection answered. Its attempts say why.</exception>
    public async Task<Result<T>> QueryAsync<T>(Prompt prompt, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(prompt);
        if (prompt.Schema != null) throw new ArgumentException("Leave Schema out when asking for a type: the type is the schema.");
        var schema = TypedSchema.Of<T>();
        T data = default!;
        var result = await SendAsync(prompt with { Schema = schema.Json }, json => data = schema.Read<T>(json), null, ct);
        return new(result, data);
    }

    /// <summary>
    /// What each connection has left, in route order, without sending a prompt. Free checks run when their reading
    /// is over a minute old, or always with <paramref name="refresh"/>. Other connections show what their last
    /// answer reported. Call it on a timer to keep a dashboard current.
    /// </summary>
    public async Task<IReadOnlyList<Availability>> GetAvailabilityAsync(bool refresh = false, CancellationToken ct = default)
    {
        var requestId = NewId();
        await Task.WhenAll(connections.Where(c => ConfigSkip(c.Route) == null)
            .Select(c => CheckQuotaAsync(c, requestId, refresh, ct)));
        return [.. connections.Select(c => new Availability(c.Route, Unavailable(c) ?? "available",
            Wait(c)?.Until, c.Limits ?? [], c.CheckedAt,
            c.Route.MonthlyBudget == null ? null : SpentThisMonth?.Invoke(c.Route),
            c.Route.MonthlyBudget == null ? null : c.Route.BudgetMonth(Clock).End))];
    }

    // With a stream, the answer's text is passed to it as it arrives.
    async Task<Result> SendAsync(Prompt prompt, Action<string>? read, Action<string>? stream, CancellationToken ct)
    {
        while (true)
        {
            try { return await SendOnceAsync(prompt, read, stream, ct); }
            // Only when nothing was sent: a prompt that failed could fail again each time a connection reopens.
            catch (UnavailableException e) when (WaitForAvailability && e.Attempts.All(a => a.Skipped) &&
                e.RetryAt is { } retry)
            {
                await Task.Delay(Pause(retry, Now), Clock, ct);
            }
        }
    }

    /// <summary>
    /// How long to wait before sending again: until a connection reopens, but at least a second, and at most an hour,
    /// as Task.Delay can't wait 50 days and a connection can reopen sooner than it said.
    /// </summary>
    internal static TimeSpan Pause(DateTimeOffset retry, DateTimeOffset now) =>
        TimeSpan.FromTicks(Math.Clamp((retry - now).Ticks, TimeSpan.TicksPerSecond, TimeSpan.TicksPerHour));

    async Task<Result> SendOnceAsync(Prompt prompt, Action<string>? read, Action<string>? stream, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        Validate(prompt);
        var requestId = NewId();
        var attempts = new List<Attempt>();
        // What you have goes first. Anything that bills waits for a second pass, in the same order.
        var billed = new List<Connection>();
        foreach (var connection in connections)
            if (await TryAsync(connection, billed) is { } result) return result;
        foreach (var connection in billed)
            if (await TryAsync(connection, null) is { } result) return result;
        ct.ThrowIfCancellationRequested();
        throw new UnavailableException([.. attempts]);

        // An answer, or null to move on. With a list to defer to, a connection that would bill goes there instead.
        async Task<Result?> TryAsync(Connection connection, List<Connection>? defer)
        {
            ct.ThrowIfCancellationRequested();
            var route = connection.Route;
            var timer = new Stopwatch();
            void Report(string status, bool skipped = false, Usage? usage = null, string? model = null, string? repair = null)
            {
                var attempt = new Attempt(requestId, route.Id, status, skipped, route.Provider, route.Mode,
                    model ?? route.Model, route.Effort, Bills(connection), skipped ? null : timer.ElapsedMilliseconds,
                    Wait(connection)?.Until, Priced(usage, connection), connection.Limits, repair);
                attempts.Add(attempt);
                file?.Write(requestId, "attempt", attempt);
                // A failing callback must never cause a completed request to be sent again.
                try { OnAttempt?.Invoke(attempt); } catch (Exception) { }
            }

            // Passes over a connection that can't be tried now, and defers one that would bill.
            bool PassOver()
            {
                if (Unavailable(connection) is { } unavailable)
                {
                    Report(unavailable, skipped: true);
                    return true;
                }
                if (defer != null && Bills(connection))
                {
                    defer.Add(connection);
                    return true;
                }
                return false;
            }

            if (PassOver())
            {
                return null;
            }
            if (CanUse?.Invoke(route) == false)
            {
                Report("preflight skipped", skipped: true);
                return null;
            }
            if (FetchQuota)
            {
                await CheckQuotaAsync(connection, requestId, force: false, ct);
            }

            Reply? reply = null;
            // Once part of an answer has been passed on, no other connection can take over.
            var wrote = false;
            Action<string>? write = stream == null ? null : text =>
            {
                wrote = true;
                stream(text);
            };
            var turn = connection.Provider.Turn;
            if (turn != null)
            {
                await turn.WaitAsync(ct);
            }
            try
            {
                // The check can find a plan used up, or running on paid overage, and the prompt this one waited for may
                // have failed.
                if (PassOver())
                {
                    return null;
                }
                // A batch answers whole, so it isn't asked to stream, and it may take far longer than an API.
                await using var call = new Call(http, settings, Clock, prompt, Key(route), route.Batch ? null : write);
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
                timeout.CancelAfter(route.Batch ? BatchCall.Wait : call.Timeout);
                file?.Write(requestId, "start", new
                {
                    route.Id, route.Model, route.Effort, PayAsYouGo = Bills(connection),
                    Images = prompt.Parts.Count(part => part.ImagePath != null)
                });
                try { OnAttemptStarting?.Invoke(route); } catch (Exception) { }
                timer.Start();
                reply = await connection.Provider.SendAsync(call, timeout.Token);
                timeout.Token.ThrowIfCancellationRequested();
                timer.Stop();
                if (reply.Limits != null) connection.Remember(reply.Limits, false, Now, Later);
                if (string.IsNullOrWhiteSpace(reply.Text)) throw new Miss("empty response");
                // A connection that can't stream gives its answer whole.
                if (!wrote) write?.Invoke(reply.Text);
                CleanJson? clean = null;
                if (read != null)
                {
                    clean = JsonRepair.Read(reply.Text);
                    read(clean.Text);
                }
                Report("ok", usage: reply.Usage, model: reply.Model, repair: clean?.Repair);
                return new Result(reply.Text, route, reply.Model ?? route.Model, [.. attempts],
                    repair => file?.Write(requestId, "json", new { repair }), clean);
            }
            catch (Miss miss)
            {
                timer.Stop();
                // An exhausted limit without its own reset waits for the failure's Retry-After, when there is one.
                if (miss.Limits != null) connection.Remember(miss.Limits, false, Now, miss.RetryAt ?? Later);
                else if (miss.Limited && FetchQuota) await CheckQuotaAsync(connection, requestId, force: true, ct);
                if (miss.RetryAt is { } until) connection.CoolDown(until, miss.Message);
                Report(miss.Message, usage: reply?.Usage ?? miss.Usage, model: reply?.Model);
                Unread(requestId, route, reply, miss.Message);
            }
            catch (Exception e) when (e is JsonException or InvalidOperationException or FormatException
                or ArgumentOutOfRangeException)
            {
                timer.Stop();
                Report(e is JsonException ? "invalid JSON" : "unexpected response", usage: reply?.Usage, model: reply?.Model);
                Unread(requestId, route, reply, e.Message);
            }
            catch (Exception e) when (e is HttpRequestException or TimeoutException or OperationCanceledException
                or System.ComponentModel.Win32Exception or IOException)
            {
                timer.Stop();
                ct.ThrowIfCancellationRequested();
                var status = e is TimeoutException or OperationCanceledException ? "timeout" : "transport unavailable";
                connection.CoolDown(Later, status);
                Report(status);
            }
            finally { turn?.Release(); }
            if (wrote) throw new UnavailableException([.. attempts]);
            return null;
        }
    }

    /// <summary>Whether a prompt sent now could cost money: an API, or a plan on paid overage.</summary>
    bool Bills(Connection connection) => connection.Route.PayAsYouGo || connection.InOverage(Now);

    /// <summary>Why a connection cannot be tried now, or null. Never sends anything.</summary>
    string? Unavailable(Connection connection) => ConfigSkip(connection.Route) ?? Wait(connection)?.Reason;

    // A plan's paid overage is allowed or not when its allowance is read, so only an API is turned away here.
    string? ConfigSkip(Route route) =>
        route.PayAsYouGo && !route.AllowPayAsYouGo ? "pay-as-you-go not allowed" :
        route.Key != null && Key(route).Length == 0 ? "key unavailable" :
        route.MonthlyBudget != null && SpentThisMonth == null ? "budget not tracked" : null;

    /// <summary>Why a connection must wait, and until when: its monthly budget is spent, or its cooldown or allowance.</summary>
    (string Reason, DateTimeOffset Until)? Wait(Connection connection)
    {
        if (connection.Route.MonthlyBudget is { } budget && SpentThisMonth?.Invoke(connection.Route) >= budget)
            return ("monthly budget reached", connection.Route.BudgetMonth(Clock).End);
        return connection.Wait(Now);
    }

    // A cost the provider didn't report comes from the connection's price, which a batch pays half of. An attempt
    // that bills has its cost in CostUsd; one a plan or a local model covered has what it would have cost in
    // ApiEquivalentUsd.
    Usage? Priced(Usage? usage, Connection connection)
    {
        if (usage == null) return null;
        var price = connection.Route.Price?.Of(usage) / (connection.Route.Batch ? 2 : 1);
        return Bills(connection)
            ? usage with { CostUsd = usage.CostUsd ?? usage.ApiEquivalentUsd ?? price, ApiEquivalentUsd = null }
            : usage with { ApiEquivalentUsd = usage.ApiEquivalentUsd ?? price };
    }

    // Read when needed, so a key set after the client was made is found, and never kept.
    static string Key(Route route) => Variables.Expand(route.Key)?.Trim() ?? "";

    /// <summary>
    /// Refreshes a free allowance reading when due, or always with <paramref name="force"/>. A failed check records
    /// an unknown allowance, which still permits a normal attempt.
    /// </summary>
    async Task CheckQuotaAsync(Connection connection, string requestId, bool force, CancellationToken ct)
    {
        if (connection.Provider is not IQuotaCheck check) return;
        await connection.CheckGate.WaitAsync(ct);
        try
        {
            if (!force && !connection.CheckDue(Now, QuotaCacheTime)) return;
            Quota? quota = null;
            try
            {
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
                timeout.CancelAfter(QuotaCheckTimeout);
                await using var call = new Call(http, settings, Clock, Prompt.None);
                quota = await check.ReadQuotaAsync(call, timeout.Token);
            }
            catch (Exception) when (!ct.IsCancellationRequested) { }
            // Paid overage is pay-as-you-go, so it keeps an exhausted plan open only with allowPayAsYouGo.
            connection.Remember(quota?.Limits ?? [], quota?.Overage == true && connection.Route.AllowPayAsYouGo, Now, Later);
            file?.Write(requestId, "quota", new { connection.Route.Id, status = quota == null ? "unavailable" : "available",
                limits = quota?.Limits, retryAt = Wait(connection)?.Until });
        }
        finally { connection.CheckGate.Release(); }
    }

    // An answer that couldn't be used goes in the log with why, so it can be looked at later. No other answer does.
    void Unread(string requestId, Route route, Reply? reply, string why)
    {
        if (string.IsNullOrWhiteSpace(reply?.Text)) return;
        file?.Write(requestId, "unread", new { route.Id, why, text = reply.Text.Length > 100_000 ? reply.Text[..100_000] : reply.Text });
    }

    /// <summary>Checks answers against a schema you wrote. A mismatch is a failure, so the next connection is tried.</summary>
    static Action<string> Contract(string schema)
    {
        JsonSchema contract;
        try { contract = JsonSchema.FromText(schema); }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            throw new ArgumentException("Schema is not a valid JSON schema.", nameof(schema), e);
        }
        return json => SchemaProblems.Check(contract, json);
    }

    static string NewId() => Guid.NewGuid().ToString("N");

    internal static void Validate(Prompt prompt)
    {
        if (prompt.Parts.Any(p => p == null)) throw new ArgumentException("A prompt part is null.");
        if (prompt.Parts.All(p => p.ImagePath == null && string.IsNullOrWhiteSpace(p.Value)))
            throw new ArgumentException("Provide a prompt or image.");
        foreach (var path in prompt.Parts.Select(p => p.ImagePath).OfType<string>())
        {
            if (!File.Exists(path)) throw new FileNotFoundException("Missing input image", path);
            _ = Call.Mime(path);
        }
    }
}
