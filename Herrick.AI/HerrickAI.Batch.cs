using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Json.Schema;
using Herrick.AI.Providers;

namespace Herrick.AI;

public sealed partial class HerrickAI
{
    readonly System.Collections.Concurrent.ConcurrentDictionary<string, DateTimeOffset> batchBlocked = new();
    readonly System.Collections.Concurrent.ConcurrentDictionary<string,
        (string? Schema, IReadOnlyList<BatchResult> Results)> individualBatches = new();

    public Task<BatchJob> SubmitBatchAsync(IEnumerable<BatchRequest> requests, CancellationToken ct = default) =>
        SubmitBatchAsync(requests, null, null, ct);

    public Task<BatchJob> SubmitBatchAsync<T>(IEnumerable<BatchRequest> requests, CancellationToken ct = default)
    {
        var schema = schemas.GetOrAdd(typeof(T), type => new TypedSchema(type));
        return SubmitBatchAsync(requests, schema.Json, json => schema.Read<T>(json), ct);
    }

    async Task<BatchJob> SubmitBatchAsync(IEnumerable<BatchRequest> requests, string? schema,
        Action<string>? read, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var inputs = requests.Take(1001).Select(item =>
        {
            if (item == null || !Regex.IsMatch(item.Id ?? "", "^[A-Za-z0-9_-]{1,64}$"))
                throw new ArgumentException("Batch IDs must contain 1–64 letters, digits, underscores or hyphens.");
            var request = new Request([new(Text: item.Prompt),
                .. (item.Images ?? []).Select(path => new Part(ImagePath: path))], schema);
            Validate(request);
            return (Id: item.Id!, Request: request);
        }).ToArray();
        if (inputs.Length is < 1 or > 1000 || inputs.Select(r => r.Id).Distinct().Count() != inputs.Length)
            throw new ArgumentException("Supply 1–1000 batch requests with unique IDs.");
        long size = inputs.Sum(r => (long)Encoding.UTF8.GetByteCount(r.Request.Parts[0].Text ?? "") +
            (schema?.Length ?? 0) + r.Request.Parts.Where(p => p.ImagePath != null).Sum(p => new FileInfo(p.ImagePath!).Length));
        if (size > BatchCall.MaxBytes) throw new ArgumentException("V1 batch input exceeds 16 MiB.");

        var requestId = Guid.NewGuid().ToString("N");
        foreach (var provider in providers)
        {
            var route = provider.Route;
            if (!route.Enabled || route.Mode != "api" || provider is not IBatchProvider batch) continue;
            ct.ThrowIfCancellationRequested();
            var skip = !settings.AllowMetered && (route.Funding == "metered" ||
                route.Funding == "credits" && !route.OverageBlocked) ? "billing disabled" :
                CanUse?.Invoke(route) == false ? "preflight skipped" :
                string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(route.KeyEnv!)) ? "key unavailable" :
                batchBlocked.TryGetValue(route.Id, out var until) && until > Now ? "batch cooldown" : null;
            void Report(string status, bool skipped = false, DateTimeOffset? retry = null)
            {
                var attempt = new Attempt(route.Id, status, retry, Provider: route.Provider, Mode: "batch",
                    Model: route.Model, Funding: route.Funding, Skipped: skipped, RequestId: requestId);
                file?.Write(requestId, "batch-attempt", attempt);
                try { Log?.Invoke(attempt); } catch (Exception) { }
            }
            if (skip != null) { Report(skip, true); continue; }
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(settings.TimeoutSeconds));
            var token = timeout.Token;
            var key = Environment.GetEnvironmentVariable(route.KeyEnv!)!.Trim();
            var call = new BatchCall(http, route, key, Clock);
            try
            {
                var bodies = new List<(string, object)>();
                foreach (var input in inputs)
                {
                    var api = new ApiCall(http, input.Request, key, settings, Clock);
                    var body = await provider.BuildApiBodyAsync(api, token);
                    bodies.Add((input.Id, body));
                }
                file?.Write(requestId, "batch-submit", new { route.Id, count = inputs.Length });
                var id = await batch.SubmitBatchAsync(call, bodies, token);
                var job = new BatchJob(route.Provider, id, route.Model, inputs.Select(r => r.Id).ToArray(), schema);
                Report("batch submitted");
                file?.Write(requestId, "batch-job", new { job.Provider, job.Id, count = inputs.Length });
                return job;
            }
            catch (BatchSubmissionException)
            {
                Report("batch acceptance unknown");
                throw;
            }
            catch (BatchRejected error)
            {
                var retry = error.RetryAt ?? Later;
                batchBlocked[route.Id] = retry;
                Report(error.Message, retry: retry);
                if (call.InputFileId != null)
                    file?.Write(requestId, "batch-upload", new { route.Provider, call.InputFileId });
            }
            catch (ArgumentException) { throw; }
            catch (Exception error) when (error is HttpRequestException or IOException or JsonException or OperationCanceledException)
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
            try { response = await QueryAsync(input.Request, ct, read); }
            catch (UnavailableException) { error = "No configured provider succeeded."; }
            results.Add(new(input.Id, response, error));
            file?.Write(requestId, "batch-item", new { customId = input.Id, status = error ?? "ok",
                provider = response?.Provider, usage = response?.Usage });
        }
        var fallback = new BatchJob("individual", requestId, "", inputs.Select(r => r.Id).ToArray(), schema);
        individualBatches[requestId] = (schema, results.ToArray());
        file?.Write(requestId, "batch-job", new { fallback.Provider, fallback.Id, count = inputs.Length });
        return fallback;
    }

    public async Task<BatchStatus> GetBatchStatusAsync(BatchJob job, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        ArgumentNullException.ThrowIfNull(job);
        if (job.IsIndividual)
        {
            _ = IndividualResults(job);
            return new("completed", true);
        }
        var (provider, batch, call) = BatchConnection(job);
        using var timeout = BatchTimeout(ct);
        var status = batch.BatchStatus(await batch.ReadBatchAsync(call, job.Id, timeout.Token));
        file?.Write(Guid.NewGuid().ToString("N"), "batch-status", new { job.Provider, job.Id, status });
        return status;
    }

    public Task<IReadOnlyList<BatchResult>> GetBatchResultsAsync(BatchJob job, CancellationToken ct = default) =>
        ReadBatchResultsAsync(job, null, ct);

    public async Task<IReadOnlyList<BatchResult<T>>> GetBatchResultsAsync<T>(BatchJob job, CancellationToken ct = default)
    {
        var schema = schemas.GetOrAdd(typeof(T), type => new TypedSchema(type));
        if (job.Schema != schema.Json) throw new ArgumentException("Retrieve this job with the same output type used at submission.");
        var data = new Dictionary<string, T>();
        var results = await ReadBatchResultsAsync(job, (id, json) => data[id] = schema.Read<T>(json), ct);
        return results.Select(r => new BatchResult<T>(r.Id,
            r.Response == null ? null : new Result<T>(r.Response, data[r.Id]), r.Error)).ToArray();
    }

    async Task<IReadOnlyList<BatchResult>> ReadBatchResultsAsync(BatchJob job,
        Action<string, string>? read, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        ArgumentNullException.ThrowIfNull(job);
        if (job.IsIndividual)
        {
            var local = IndividualResults(job);
            foreach (var item in local)
                if (item.Response is { } response) read?.Invoke(item.Id, response.AsJson());
            return local.ToArray();
        }
        var (provider, batch, call) = BatchConnection(job);
        using var timeout = BatchTimeout(ct);
        var doc = await batch.ReadBatchAsync(call, job.Id, timeout.Token);
        var status = batch.BatchStatus(doc);
        if (!status.IsCompleted) throw new InvalidOperationException("The batch is still processing. Check its status again later.");
        var rows = await batch.ReadBatchResultsAsync(call, job, doc, timeout.Token);
        if (rows.Any(r => !job.RequestIds.Contains(r.Id)) || rows.GroupBy(r => r.Id).Any(g => g.Count() > 1))
            throw new JsonException("The provider returned duplicate or unknown batch result IDs.");
        var byId = rows.ToDictionary(r => r.Id);
        var contract = job.Schema == null ? null : JsonSchema.FromText(job.Schema);
        var results = new List<BatchResult>();
        foreach (var id in job.RequestIds)
        {
            ct.ThrowIfCancellationRequested();
            var requestId = Guid.NewGuid().ToString("N");
            Reply? answer = null;
            Result? response = null;
            string? error = null;
            CleanJson? clean = null;
            try
            {
                if (!byId.TryGetValue(id, out var row)) throw new Miss("No result returned for this request.");
                if (row.Error != null) throw new Miss(row.Error);
                answer = provider.ParseApiReply(row.Body!);
                if (string.IsNullOrWhiteSpace(answer.Text)) throw new Miss("empty response");
                if (contract != null)
                {
                    clean = JsonRepair.Read(answer.Text);
                    if (!contract.Evaluate(JsonNode.Parse(clean.Text)).IsValid) throw new Miss("schema mismatch");
                    read?.Invoke(id, clean.Text);
                }
            }
            catch (Miss failure) { error = failure.Message; }
            catch (Exception failure) when (failure is JsonException or InvalidOperationException or FormatException or ArgumentOutOfRangeException)
            { error = "invalid batch response"; }
            var attempt = new Attempt(provider.Route.Id, error ?? "ok", Usage: answer?.Usage, Provider: job.Provider,
                Mode: "batch", Model: answer?.Model ?? job.Model, Funding: provider.Route.Funding,
                JsonRepair: clean?.Repair, RequestId: requestId);
            file?.Write(requestId, "batch-result", new { job.Id, customId = id, attempt });
            try { Log?.Invoke(attempt); } catch (Exception) { }
            if (error == null)
                response = new Result(answer!.Text, provider.Route, answer.Model ?? job.Model, [attempt],
                    repair => file?.Write(requestId, "json", new { repair }), clean);
            results.Add(new(id, response, error));
        }
        return results;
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

    (Provider Provider, IBatchProvider Batch, BatchCall Call) BatchConnection(BatchJob job)
    {
        ArgumentNullException.ThrowIfNull(job);
        var pattern = job.Provider == "gemini" ? "^batches/[A-Za-z0-9_-]+$" : "^[A-Za-z0-9_-]+$";
        if (!Regex.IsMatch(job.Id ?? "", pattern) || job.RequestIds is not { Count: > 0 and <= 1000 } ||
            job.RequestIds.Distinct().Count() != job.RequestIds.Count ||
            job.RequestIds.Any(id => !Regex.IsMatch(id ?? "", "^[A-Za-z0-9_-]{1,64}$")))
            throw new ArgumentException("Invalid batch handle.");
        var provider = providers.FirstOrDefault(p => p.Route is { Enabled: true, Mode: "api" } && p.Route.Provider == job.Provider)
            ?? throw new InvalidOperationException("Configure the original API provider to retrieve this batch.");
        if (provider is not IBatchProvider batch) throw new NotSupportedException("This provider has no batch adapter.");
        var key = Environment.GetEnvironmentVariable(provider.Route.KeyEnv!)?.Trim();
        if (string.IsNullOrEmpty(key)) throw new InvalidOperationException("The original batch provider's API key is unavailable.");
        return (provider, batch, new BatchCall(http, provider.Route, key, Clock));
    }

    CancellationTokenSource BatchTimeout(CancellationToken ct)
    {
        var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(settings.TimeoutSeconds));
        return timeout;
    }
}
