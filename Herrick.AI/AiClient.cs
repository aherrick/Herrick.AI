using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;
using Herrick.AI.Providers;
using Json.Schema;
using Microsoft.Extensions.AI;

namespace Herrick.AI;

public sealed class AiClient
{
    static readonly HttpClient Shared = new(new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false })
        { Timeout = Timeout.InfiniteTimeSpan };
    readonly Settings settings;
    readonly Provider[] providers;
    readonly HttpClient http;
    readonly TextLog? file;
    public string? LogPath => file?.PathToday;
    public string? LogError => file?.Error;
    readonly ConcurrentDictionary<string, DateTimeOffset> blocked = new();
    public JsonSerializerOptions JsonOptions { get; set; } = JsonSerializerOptions.Web;

    // Optional preflight for an application's own spend ledger or account quota snapshot.
    public Func<Route, bool>? CanUse { get; set; }
    public Action<Route>? OnAttemptStarting { get; set; }
    public Action<Attempt>? Log { get; set; }
    public bool FetchQuota { get; set; }
    public TimeProvider Clock { get; init; } = TimeProvider.System;
    DateTimeOffset Now => Clock.GetUtcNow();
    DateTimeOffset Later => Now.AddSeconds(settings.CooldownSeconds);

    public static AiClient Load(string? path = null, HttpClient? http = null) =>
        new(Settings.Load(path), http);

    public async Task<CodexUsage> GetCodexUsageAsync(bool refresh = false, CancellationToken ct = default)
    {
        var provider = providers.OfType<OpenAIProvider>().FirstOrDefault(p => p.Route is { Mode: "local", Enabled: true })
            ?? throw new InvalidOperationException("Enable openai.local to read its Codex allowance.");
        try { return await CodexQuotaAsync(provider, refresh, ct); }
        catch (Miss error) { throw new InvalidOperationException(error.Message, error); }
    }

    async Task<CodexUsage> CodexQuotaAsync(OpenAIProvider provider, bool refresh, CancellationToken ct,
        string? requestId = null)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(8));
        using var cli = new CliCall(new Request([]), settings, Clock);
        var usage = await provider.GetUsageAsync(cli, Now, refresh, timeout.Token);
        file?.Write(requestId ?? Guid.NewGuid().ToString("N"), "quota", new { provider.Route.Id, usage });
        return usage;
    }

    public AiClient(Settings config, HttpClient? http = null)
    {
        settings = config;
        if (config.LogToFile) file = new TextLog(config.LogDirectory, () => Now);
        FetchQuota = config.FetchQuota;
        providers = config.GetRoutes().Select(Provider.Create).ToArray();
        this.http = http ?? Shared;
    }

    public Task<Result<string>> QueryAsync(string prompt, CancellationToken ct = default) =>
        QueryAsync<string>(new Request([new(Text: prompt)]), ct);

    public Task<Result<string>> QueryAsync(Request request, CancellationToken ct = default) =>
        QueryAsync<string>(request, ct);

    public Task<Result<string>> QueryAsync(string prompt, IEnumerable<string> images, CancellationToken ct = default) =>
        QueryAsync(new Request([new(Text: prompt), .. images.Select(path => new Part(ImagePath: path))]), ct);

    public Task<Result<T>> QueryAsync<T>(string prompt, string schema, IEnumerable<string>? images = null,
        CancellationToken ct = default) =>
        QueryAsync<T>(new Request([new(Text: prompt), .. (images ?? []).Select(path => new Part(ImagePath: path))],
            Schema: schema), ct);

    public async Task<ChatResponse> ChatAsync(string prompt, ResponseFormat format = ResponseFormat.Text,
        CancellationToken ct = default)
    {
        var request = new Request([new(Text: prompt)]) { JsonOnly = format == ResponseFormat.Json };
        var result = await QueryAsync(request, ct);
        return ToChatResponse(result);
    }

    internal ChatResponse ToChatResponse(Result<string> result) =>
        ChatResponseExtensions.Create(result, JsonOptions, repair =>
            file?.Write(result.Attempts[^1].RequestId!, "json", new { repair }));

    public async Task<Result<T>> QueryAsync<T>(Request request, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        var (schema, images) = Validate<T>(request);
        if (request.JsonOnly)
            request = request with { Instructions = (request.Instructions + "\nReturn only a JSON object.").Trim() };
        var attempts = new List<Attempt>();
        var requestId = Guid.NewGuid().ToString("N");
        foreach (var provider in providers)
        {
            ct.ThrowIfCancellationRequested();
            var route = provider.Route;
            if (!route.Enabled) continue;
            var id = route.Id;
            var timer = new Stopwatch();

            void Report(Attempt attempt)
            {
                attempt = attempt with
                {
                    Provider = route.Provider, Mode = route.Mode,
                    Model = attempt.Model ?? route.Model, Effort = route.Effort, Funding = route.Funding,
                    ElapsedMilliseconds = attempt.Skipped ? null : timer.ElapsedMilliseconds,
                    RequestId = requestId
                };
                attempts.Add(attempt);
                file?.Write(requestId, "attempt", attempt);
                // A logger failure must never submit a completed request twice.
                try { Log?.Invoke(attempt); } catch (Exception) { }
            }

            if (SkipReason(provider, images) is { } skip)
            {
                Report(skip with { Skipped = true });
                continue;
            }

            if (FetchQuota)
            {
                var quota = await CheckQuotaAsync(provider, requestId, ct);
                if (quota?.RetryAt is { } reset && reset > Now)
                {
                    Block(id, reset);
                    Report(new(id, route.Provider == "openai" && route.Mode == "local"
                        ? "Codex allowance exhausted" : "allowance exhausted", reset, Limits: quota.Limits, Skipped: true));
                    continue;
                }
            }

            file?.Write(requestId, "start", new { route.Id, route.Model, route.Effort, route.Funding });
            try { OnAttemptStarting?.Invoke(route); } catch (Exception) { }
            timer.Start();
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(settings.TimeoutSeconds));
            var token = timeout.Token;
            Reply? answer = null;
            string? repair = null;
            try
            {
                answer = await SendAsync(provider, request, token);
                token.ThrowIfCancellationRequested();
                timer.Stop();
                if (answer.Limits == null && FetchQuota && route.Mode == "local")
                    answer = answer with { Limits = await ReadQuotaAsync(provider, request, ct) };
                provider.RememberQuota(answer.Limits, Now, Later);
                ct.ThrowIfCancellationRequested();
                if (answer.Reset is { } reset) Block(id, reset);
                var data = ReadAnswer<T>(answer.Text, schema, out repair);
                Report(new(id, "ok", answer.Reset, answer.Usage, answer.Limits, Model: answer.Model, JsonRepair: repair));
                return new(data, route, answer.Model ?? route.Model, attempts.ToArray()) { Text = answer.Text };
            }
            catch (Miss error)
            {
                timer.Stop();
                var until = error.Until;
                var limits = error.Limits ?? answer?.Limits;
                if (limits == null && FetchQuota && error.Message == "CLI limit")
                    limits = await ReadQuotaAsync(provider, request, ct);
                provider.RememberQuota(limits, Now, error.Until ?? Later);
                if (error.Message is "CLI limit" or "plan exhausted" or "HTTP 429")
                {
                    var quotaReset = ProviderQuota.From(limits, Now, error.Until ?? Later).RetryAt;
                    if (quotaReset > until || until == null) until = quotaReset ?? until;
                }
                if (until is { } reset) Block(id, reset);
                Report(new(id, error.Message, until, answer?.Usage, limits, Model: answer?.Model, JsonRepair: repair));
            }
            catch (JsonException) { Report(new(id, "invalid JSON", null, answer?.Usage, answer?.Limits, JsonRepair: repair)); }
            catch (Exception ex) when (ex is HttpRequestException or TimeoutException or
                OperationCanceledException or System.ComponentModel.Win32Exception or IOException)
            {
                ct.ThrowIfCancellationRequested();
                var retry = Later;
                Block(id, retry);
                Report(new(id, ex is TimeoutException or OperationCanceledException
                    ? "timeout" : "transport unavailable", retry));
            }
        }
        ct.ThrowIfCancellationRequested();
        throw new UnavailableException(attempts.ToArray());
    }

    void Block(string id, DateTimeOffset until) =>
        blocked.AddOrUpdate(id, until, (_, old) => old > until ? old : until);

    async Task<ProviderQuota?> CheckQuotaAsync(Provider provider, string requestId, CancellationToken ct)
    {
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(8));
            using var cli = new CliCall(new Request([]), settings, Clock);
            var quota = await provider.CheckQuotaAsync(cli, timeout.Token);
            if (provider.SupportsQuotaQuery || quota != null)
                file?.Write(requestId, "quota", new { provider.Route.Id,
                    status = quota?.Limits == null ? "unavailable" : "available",
                    quota?.CheckedAt, quota?.Limits, quota?.RetryAt });
            return quota;
        }
        catch (Exception) when (!ct.IsCancellationRequested)
        {
            file?.Write(requestId, "quota", new { provider.Route.Id, status = "unavailable" });
            return null;
        }
    }

    async Task<Limit[]?> ReadQuotaAsync(Provider provider, Request request, CancellationToken ct)
    {
        // Quota reporting has its own deadline. A failed lookup must never retry a completed prompt.
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(8));
            using var cli = new CliCall(request, settings, Clock);
            return await provider.ReadQuotaAsync(cli, timeout.Token);
        }
        catch (Exception) when (!ct.IsCancellationRequested) { return null; }
    }

    Attempt? SkipReason(Provider provider, bool images)
    {
        var route = provider.Route;
        if (!settings.AllowMetered && (route.Funding == "metered" ||
            route.Funding == "credits" && !route.OverageBlocked))
            return new(route.Id, "billing disabled");
        if (images && !provider.SupportsImages) return new(route.Id, "text only");
        if (blocked.TryGetValue(route.Id, out var until) && until > Now)
            return new(route.Id, "cooldown", until);
        if (CanUse?.Invoke(route) == false) return new(route.Id, "preflight skipped");
        if (route.Mode == "api" && string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(route.KeyEnv!)))
            return new(route.Id, "key unavailable");
        return null;
    }

    async Task<Reply> SendAsync(Provider provider, Request request, CancellationToken ct)
    {
        if (provider.UsesHttp)
        {
            var key = provider.Route.KeyEnv is { } name ? Environment.GetEnvironmentVariable(name)?.Trim() : "";
            if (provider.Route.Mode == "api" && string.IsNullOrEmpty(key)) throw new Miss("key unavailable");
            var api = new ApiCall(http, request, key ?? "", settings, Clock);
            return await provider.QueryApiAsync(api, ct);
        }

        using var cli = new CliCall(request, settings, Clock);
        return await provider.QueryLocalAsync(cli, ct);
    }

    static (JsonSchema? Schema, bool Images) Validate<T>(Request request)
    {
        if (request.Parts.All(p => p.ImagePath == null && string.IsNullOrWhiteSpace(p.Text))
            || typeof(T) != typeof(string) && request.Schema is null)
            throw new ArgumentException("Provide content and a JSON schema for typed results.");
        var schema = request.Schema is null ? null : JsonSchema.FromText(request.Schema);
        var images = false;
        foreach (var part in request.Parts)
        {
            if ((part.ImagePath is null) == (part.Text is null))
                throw new ArgumentException("Set exactly one of Text or ImagePath.");
            if (part.ImagePath is not { } path) continue;
            images = true;
            if (!File.Exists(path)) throw new FileNotFoundException("Missing input image", path);
            _ = ApiCall.Mime(path);
        }
        return (schema, images);
    }

    T ReadAnswer<T>(string text, JsonSchema? schema, out string? repair)
    {
        repair = null;
        if (string.IsNullOrWhiteSpace(text)) throw new Miss("empty response");
        if (schema is null) return (T)(object)text;

        var clean = JsonRepair.Read(text);
        repair = clean.Repair;
        var node = JsonNode.Parse(clean.Text);
        if (node is null || !schema.Evaluate(node).IsValid) throw new Miss("schema mismatch");
        if (typeof(T) == typeof(string)) return (T)(object)clean.Text;
        return node.Deserialize<T>(JsonOptions) ?? throw new Miss("null result");
    }
}
