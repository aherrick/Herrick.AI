using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Json.Schema;
using Herrick.AI.Providers;

namespace Herrick.AI;

public sealed partial class HerrickAI
{
    [GeneratedRegex("^[A-Za-z0-9_-]{1,64}$")]
    private static partial Regex BatchId();
    [GeneratedRegex("^batches/[A-Za-z0-9_-]+$")]
    private static partial Regex GeminiJobId();
    [GeneratedRegex("^[A-Za-z0-9_-]+$")]
    private static partial Regex JobId();
    // Native batch allowance is separate from live allowance, so its cooldowns are kept apart.
    readonly ConcurrentDictionary<string, DateTimeOffset> batchCooldowns = new();
    // Batches run one request at a time keep their results here, in this client only.
    readonly ConcurrentDictionary<string, (string? Schema, IReadOnlyList<BatchResult> Results)> individualBatches = new();

    /// <summary>
    /// Submits up to 1,000 requests to the first configured native batch API that accepts them. Without one, runs
    /// them one at a time through the normal connections and returns once they are done.
    /// </summary>
    public Task<BatchJob> SubmitBatchAsync(IEnumerable<BatchRequest> requests, CancellationToken ct = default) =>
        SubmitBatchAsync(requests, null, null, ct);

    /// <summary>Submits up to 1,000 requests for a <typeparamref name="T"/> each, like the untyped batch.</summary>
    public Task<BatchJob> SubmitBatchAsync<T>(IEnumerable<BatchRequest> requests, CancellationToken ct = default)
    {
        var schema = Schema<T>();
        return SubmitBatchAsync(requests, schema.Json, json => schema.Read<T>(json), ct);
    }

    async Task<BatchJob> SubmitBatchAsync(IEnumerable<BatchRequest> requests, string? schema, Action<string>? read,
        CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var inputs = BatchInputs(requests, schema);
        var ids = inputs.Select(input => input.Id).ToArray();
        var requestId = NewId();
        // Batch APIs are pay-as-you-go, so they go in the order of your settings.
        foreach (var connection in connections)
        {
            if (connection.Provider is not ApiProvider api || api is not IBatchApi batch) continue;
            ct.ThrowIfCancellationRequested();
            var route = connection.Route;
            void Report(string status, bool skipped = false, DateTimeOffset? retry = null) =>
                Record(requestId, "batch-attempt", new Attempt(requestId, route.Id, status, skipped, route.Provider,
                    "batch", route.Model, route.Effort, PayAsYouGo: true, RetryAt: retry));

            // A batch's cost is known only once it's done, so a monthly budget can't hold it back.
            var skip = ConfigSkip(route) ?? (route.MonthlyBudget != null ? "budget can't limit a batch" : null) ??
                (CanUse?.Invoke(route) == false ? "preflight skipped" : null) ??
                (batchCooldowns.TryGetValue(route.Id, out var until) && until > Now ? "batch cooldown" : null);
            if (skip != null)
            {
                Report(skip, skipped: true);
                continue;
            }

            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(settings.TimeoutSeconds));
            var key = Key(route);
            var call = new BatchCall(http, route.Provider, batch.BatchRoot, api.Headers(key), Clock);
            try
            {
                var bodies = new List<(string, object)>();
                foreach (var input in inputs)
                {
                    await using var item = new Call(http, settings, Clock, input.Prompt, key);
                    bodies.Add((input.Id, await api.BodyAsync(item, timeout.Token)));
                }
                file?.Write(requestId, "batch-submit", new { route.Id, count = inputs.Length });
                var job = new BatchJob(route.Provider, await batch.SubmitBatchAsync(call, bodies, timeout.Token),
                    route.Model, ids, schema) { Account = route.Account };
                Report("batch submitted");
                file?.Write(requestId, "batch-job", new { job.Provider, job.Id, count = inputs.Length });
                return job;
            }
            catch (BatchSubmissionException)
            {
                Report("batch acceptance unknown");
                throw;
            }
            catch (BatchRejected rejected)
            {
                var retry = rejected.RetryAt ?? Later;
                batchCooldowns[route.Id] = retry;
                Report(rejected.Message, retry: retry);
                if (call.InputFileId != null)
                    file?.Write(requestId, "batch-upload", new { route.Provider, call.InputFileId });
            }
            // Claude's API looks up its model's output limit while the requests are prepared, before anything is sent.
            catch (Miss miss)
            {
                Report(miss.Message);
            }
            catch (Exception e) when (e is HttpRequestException or IOException or JsonException or OperationCanceledException)
            {
                ct.ThrowIfCancellationRequested();
                Report("batch preparation unavailable");
            }
        }

        ct.ThrowIfCancellationRequested();
        file?.Write(requestId, "batch-fallback", new { count = inputs.Length, mode = "individual" });
        var results = new List<BatchResult>();
        foreach (var input in inputs)
        {
            ct.ThrowIfCancellationRequested();
            Result? response = null;
            string? error = null;
            try { response = await SendAsync(input.Prompt, read, null, ct); }
            catch (UnavailableException) { error = "No configured provider succeeded."; }
            results.Add(new(input.Id, response, error));
            file?.Write(requestId, "batch-item", new { customId = input.Id, status = error ?? "ok",
                provider = response?.Provider, usage = response?.Usage });
        }
        individualBatches[requestId] = (schema, results.ToArray());
        file?.Write(requestId, "batch-job", new { Provider = "individual", Id = requestId, count = inputs.Length });
        return new BatchJob("individual", requestId, "", ids, schema);
    }

    /// <summary>Asks the provider where a batch is. Free.</summary>
    public async Task<BatchStatus> GetBatchStatusAsync(BatchJob job, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        ArgumentNullException.ThrowIfNull(job);
        if (job.IsIndividual)
        {
            _ = IndividualResults(job);
            return new("completed", true);
        }
        var (_, batch, call) = BatchConnection(job);
        using var timeout = BatchTimeout(ct);
        var status = batch.BatchStatus(await batch.ReadBatchAsync(call, job.Id, timeout.Token));
        file?.Write(NewId(), "batch-status", new { job.Provider, job.Id, status });
        return status;
    }

    /// <summary>Reads a finished batch's answers, in the order sent.</summary>
    public Task<IReadOnlyList<BatchResult>> GetBatchResultsAsync(BatchJob job, CancellationToken ct = default) =>
        ReadBatchResultsAsync(job, null, ct);

    /// <summary>Reads a finished typed batch's answers, in the order sent. Use the type it was submitted with.</summary>
    public async Task<IReadOnlyList<BatchResult<T>>> GetBatchResultsAsync<T>(BatchJob job, CancellationToken ct = default)
    {
        var schema = Schema<T>();
        if (job.Schema != schema.Json) throw new ArgumentException("Retrieve this job with the same output type used at submission.");
        var data = new Dictionary<string, T>();
        var results = await ReadBatchResultsAsync(job, (id, json) => data[id] = schema.Read<T>(json), ct);
        return [.. results.Select(r => new BatchResult<T>(r.Id,
            r.Response == null ? null : new Result<T>(r.Response, data[r.Id]), r.Error))];
    }

    async Task<IReadOnlyList<BatchResult>> ReadBatchResultsAsync(BatchJob job, Action<string, string>? read,
        CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        ArgumentNullException.ThrowIfNull(job);
        if (job.IsIndividual)
        {
            var saved = IndividualResults(job);
            foreach (var item in saved)
                if (item.Response is { } response) read?.Invoke(item.Id, response.AsJson());
            return [.. saved];
        }
        var (api, batch, call) = BatchConnection(job);
        using var timeout = BatchTimeout(ct);
        var doc = await batch.ReadBatchAsync(call, job.Id, timeout.Token);
        if (!batch.BatchStatus(doc).IsCompleted)
            throw new InvalidOperationException("The batch is still processing. Check its status again later.");
        var rows = await batch.ReadBatchResultsAsync(call, job, doc, timeout.Token);
        if (rows.Any(r => !job.RequestIds.Contains(r.Id)) || rows.GroupBy(r => r.Id).Any(g => g.Count() > 1))
            throw new JsonException("The provider returned duplicate or unknown batch result IDs.");
        var byId = rows.ToDictionary(r => r.Id);
        var contract = job.Schema == null ? null : JsonSchema.FromText(job.Schema);
        var route = api.Route;
        var results = new List<BatchResult>();
        foreach (var id in job.RequestIds)
        {
            ct.ThrowIfCancellationRequested();
            var requestId = NewId();
            Reply? answer = null;
            string? error = null;
            CleanJson? clean = null;
            try
            {
                if (!byId.TryGetValue(id, out var row)) throw new Miss("No result returned for this request.");
                if (row.Error != null) throw new Miss(row.Error);
                answer = api.Parse(row.Body!);
                if (string.IsNullOrWhiteSpace(answer.Text)) throw new Miss("empty response");
                if (contract != null)
                {
                    clean = JsonRepair.Read(answer.Text);
                    SchemaProblems.Check(contract, clean.Text);
                    read?.Invoke(id, clean.Text);
                }
            }
            catch (Miss failure)
            {
                error = failure.Message;
                Unread(requestId, route, answer, failure.Message);
            }
            catch (Exception failure) when (failure is JsonException or InvalidOperationException or FormatException
                or ArgumentOutOfRangeException)
            {
                error = "invalid batch response";
                Unread(requestId, route, answer, failure.Message);
            }
            var attempt = new Attempt(requestId, route.Id, error ?? "ok", false, job.Provider, "batch",
                answer?.Model ?? job.Model, route.Effort, PayAsYouGo: true, Usage: answer?.Usage, JsonRepair: clean?.Repair);
            Record(requestId, "batch-result", attempt, new { job.Id, customId = id, attempt });
            results.Add(new(id, error != null ? null : new Result(answer!.Text, route, answer.Model ?? job.Model,
                [attempt], repair => file?.Write(requestId, "json", new { repair }), clean), error));
        }
        return results;
    }

    static (string Id, Prompt Prompt)[] BatchInputs(IEnumerable<BatchRequest> requests, string? schema)
    {
        var inputs = requests.Take(1001).Select(item =>
        {
            if (item == null || !BatchId().IsMatch(item.Id ?? ""))
                throw new ArgumentException("Batch IDs must contain 1–64 letters, digits, underscores or hyphens.");
            var prompt = Prompt.From(item.Prompt, item.Images) with { Schema = schema };
            Validate(prompt);
            return (Id: item.Id!, Prompt: prompt);
        }).ToArray();
        if (inputs.Length is < 1 or > 1000 || inputs.DistinctBy(r => r.Id).Count() != inputs.Length)
            throw new ArgumentException("Supply 1–1000 batch requests with unique IDs.");
        var size = inputs.Sum(r => (long)Encoding.UTF8.GetByteCount(r.Prompt.Parts[0].Value ?? "") + (schema?.Length ?? 0) +
            r.Prompt.Parts.Where(p => p.ImagePath != null).Sum(p => new FileInfo(p.ImagePath!).Length));
        if (size > BatchCall.MaxBytes) throw new ArgumentException("V1 batch input exceeds 16 MiB.");
        return inputs;
    }

    IReadOnlyList<BatchResult> IndividualResults(BatchJob job)
    {
        if (!individualBatches.TryGetValue(job.Id, out var saved))
            throw new InvalidOperationException("Individual batch results are available only on the client that submitted them.");
        if (job.Schema != saved.Schema || job.RequestIds == null ||
            !job.RequestIds.SequenceEqual(saved.Results.Select(r => r.Id)))
            throw new ArgumentException("Invalid individual batch handle.");
        return saved.Results;
    }

    (ApiProvider Api, IBatchApi Batch, BatchCall Call) BatchConnection(BatchJob job)
    {
        ArgumentNullException.ThrowIfNull(job);
        var jobId = job.Provider == "gemini" ? GeminiJobId() : JobId();
        if (!jobId.IsMatch(job.Id ?? "") || job.RequestIds is not { Count: > 0 and <= 1000 } ||
            job.RequestIds.Distinct().Count() != job.RequestIds.Count ||
            job.RequestIds.Any(id => !BatchId().IsMatch(id ?? "")))
            throw new ArgumentException("Invalid batch handle.");
        var connection = connections.FirstOrDefault(c => c.Route.Mode == "api" && c.Route.Provider == job.Provider &&
                c.Route.Account == job.Account)
            ?? throw new InvalidOperationException("Configure the original API provider to retrieve this batch.");
        if (connection.Provider is not ApiProvider api || api is not IBatchApi batch)
            throw new NotSupportedException("This provider has no batch API.");
        var key = Key(connection.Route);
        if (key.Length == 0) throw new InvalidOperationException("The original batch provider's API key is unavailable.");
        return (api, batch, new BatchCall(http, connection.Route.Provider, batch.BatchRoot, api.Headers(key), Clock));
    }

    CancellationTokenSource BatchTimeout(CancellationToken ct)
    {
        var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(settings.TimeoutSeconds));
        return timeout;
    }
}
