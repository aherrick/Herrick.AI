namespace Herrick.AI;

/// <summary>One prompt in a batch.</summary>
/// <param name="Id">Your name for it, to match its result: 1 to 64 letters, digits, underscores or hyphens.</param>
/// <param name="Prompt">The prompt.</param>
/// <param name="Images">Image files that follow the prompt: JPEG, PNG or WebP.</param>
public sealed record BatchRequest(string Id, string Prompt, IReadOnlyList<string>? Images = null);

/// <summary>
/// A submitted batch. Save it to check on the batch after a restart: it holds identifiers and a schema, never keys,
/// prompts or images. A batch that ran one prompt at a time can be read only by the client that ran it.
/// </summary>
/// <param name="Provider">The provider whose batch API took it, or "individual".</param>
/// <param name="Id">The provider's batch ID.</param>
/// <param name="Model">The model it asked for.</param>
/// <param name="RequestIds">Your request IDs, in the order sent.</param>
/// <param name="Schema">The JSON schema of a typed batch.</param>
public sealed record BatchJob(string Provider, string Id, string Model, IReadOnlyList<string> RequestIds, string? Schema = null)
{
    /// <summary>
    /// The connection that took it, by its name in the settings, such as "openai", or "openaiWork" for a second account.
    /// Its results are read with the same key.
    /// </summary>
    public string Name { get; init; } = Provider;

    /// <summary>True when no batch API took it, so its prompts ran one at a time.</summary>
    public bool IsIndividual => Provider == "individual";
}

/// <summary>Where a batch is.</summary>
/// <param name="State">The provider's own word for it.</param>
/// <param name="IsCompleted">True once its results can be read.</param>
public sealed record BatchStatus(string State, bool IsCompleted);

/// <summary>One prompt's result in a finished batch: an answer, or why there is none.</summary>
/// <param name="Id">The request's ID.</param>
/// <param name="Response">The answer, or null.</param>
/// <param name="Error">Why there is no answer.</param>
public sealed record BatchResult(string Id, Result? Response, string? Error);

/// <summary>One prompt's result in a finished typed batch: an answer, or why there is none.</summary>
/// <param name="Id">The request's ID.</param>
/// <param name="Response">The answer, or null.</param>
/// <param name="Error">Why there is no answer.</param>
public sealed record BatchResult<T>(string Id, Result<T>? Response, string? Error);

/// <summary>
/// A batch was sent, but whether the provider took it is unknown. Check with the provider before sending it again, or
/// it may be charged twice.
/// </summary>
public sealed class BatchSubmissionException(string provider, string? inputFileId, Exception cause)
    : Exception("Batch acceptance is unknown. Check the provider before resubmitting to avoid duplicate charges.", cause)
{
    /// <summary>The provider it was sent to.</summary>
    public string Provider { get; } = provider;
    /// <summary>The uploaded input file, for OpenAI batches.</summary>
    public string? InputFileId { get; } = inputFileId;
}
