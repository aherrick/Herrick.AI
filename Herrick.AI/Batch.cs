namespace Herrick.AI;

public sealed record BatchRequest(string Id, string Prompt, IReadOnlyList<string>? Images = null);

// Native jobs can resume after restarting. Individual fallback results belong to this client.
// It contains identifiers and a schema, never credentials or prompt/image content.
public sealed record BatchJob(string Provider, string Id, string Model, IReadOnlyList<string> RequestIds, string? Schema = null)
{
    public bool IsIndividual => Provider == "individual";
}

public sealed record BatchStatus(string State, bool IsCompleted);
public sealed record BatchResult(string Id, Result? Response, string? Error);
public sealed record BatchResult<T>(string Id, Result<T>? Response, string? Error);

public sealed class BatchSubmissionException(string provider, string? inputFileId, Exception cause)
    : Exception("Batch acceptance is unknown. Check the provider before resubmitting to avoid duplicate charges.", cause)
{
    public string Provider { get; } = provider;
    public string? InputFileId { get; } = inputFileId;
}
