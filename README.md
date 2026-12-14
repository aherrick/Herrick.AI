# Herrick.AI

[![Build](https://github.com/aherrick/Herrick.AI/actions/workflows/build.yml/badge.svg?branch=main)](https://github.com/aherrick/Herrick.AI/actions/workflows/build.yml)

One .NET 10 client. Providers tried from top to bottom in your JSON. Automatic failover.

## Quick start

Install and sign in to the providers you want using the table below. Put this in `ai.json` beside your executable or in your working directory.

```json
{
  "logToFile": true,
  "gemini": { "model": "gemini-4-hydrogen-low", "local": {} },
  "grok": { "model": "grok-4.7", "local": {} }
}
```

```csharp
using Herrick.AI;

var ai = new HerrickAI();
var reply = await ai.QueryAsync("Hello!");
Console.WriteLine(reply.Text);
```

Gemini runs first. If it fails or has no allowance left, Grok runs next. Move a provider up or down in the file to change the sequence.

Create the client once. It reads `ai.json` and keeps its quota cache and cooldowns for its lifetime. Each prompt starts fresh. A new client starts a fresh cache.

## Providers

Install commands are for PowerShell. Reopen your terminal after installation.

| Provider | Install in PowerShell | Sign in or load |
| --- | --- | --- |
| Gemini | `winget install Google.AntigravityCLI` | `agy`, then Google sign-in |
| Grok | `winget install xAI.GrokBuild` | `grok login` |
| OpenAI / Codex | `winget install OpenAI.Codex` | `codex login`, then ChatGPT |
| Claude | `winget install Anthropic.ClaudeCode` | `claude auth login` |
| Foundry Local | `winget install Microsoft.FoundryLocal` | `foundry run qwen2.5-0.5b` |
| Ollama | `winget install -e --id Ollama.Ollama` | `ollama run <model>` |

`local` runs a CLI or local model server. Gemini, Grok, Codex and Claude CLIs send prompts to the cloud. Foundry Local and Ollama run local models.

Cloud APIs use the `gemini`, `grok`, `openai`, `claude` or `azureFoundry` configuration key and need an API key. Azure Foundry is separate from Foundry Local.

For local servers, `"model": "auto"` selects an available model. Foundry requires a loaded model. Ollama defaults to `http://localhost:11434`.

## Configuration

| Setting | What it does |
| --- | --- |
| `local` / `api` | Configure either or both inside one provider object |
| Add or remove an entry | Configured providers and modes are active. Omitted providers and modes are never tried. |
| Position in JSON | Top to bottom, including `local` and `api` within each provider. No priority numbers. |
| `model` / `effort` | Provider settings, optionally overridden inside a mode |
| `fetchQuota` | Enabled by default. Checks supported quotas before sending. |
| `logToFile` | Write diagnostics to a daily text file |
| `allowMetered` | Disabled by default. Enable to allow configured paid connections. |

For an API, set `api.keyEnv` to the name of an environment variable holding your key. Azure Foundry also needs `api.endpointEnv` pointing to an HTTPS endpoint ending in `/openai/v1/`, and `model` set to your deployment name. Check account billing and overage settings separately.

The supplied [ai.json](ai.json) configures Gemini, Grok, Foundry Local, then Codex. Add, remove or move entries to choose your chain. Remove a provider to stop using it, or remove just its `local` or `api` entry to stop that connection. There is no `enabled` setting. The SDK stops at the first valid response.

## Usage, cache and logs

| Connection | Quota check |
| --- | --- |
| Codex, Gemini CLI, Grok CLI | Separate usage query, cached for up to 60 seconds |
| Claude Code and cloud APIs | Limits reported by earlier requests |
| Foundry Local and Ollama | Local model availability, no subscription quota |

Known exhausted connections wait until their reset. Unknown quota allows a normal attempt. A new client starts with an empty cache. Conversation history is never kept.

`reply.Usage` exposes reported tokens. `reply.Attempts` lists checks, skips and outcomes. `reply.Limits` exposes remaining quota, and `reply.Usage` includes reported costs.

Logs capture checks, skips, failures, successes, latency, usage and resets. They exclude prompts, answers and API keys. On Windows, find them under `%LOCALAPPDATA%\Herrick.AI\logs`. Missing usage stays unknown.

To read Codex allowance without sending a prompt, call `await ai.GetCodexUsageAsync()` on the same client.

## Typed responses and images

Use `QueryAsync<T>` to get a C# object from the same client.

```csharp
var house = await ai.QueryAsync<House>("Describe a red house.");
Console.WriteLine(house.Data.Color);

record House(string Color);
```

The SDK generates a JSON schema from `House`, sends it through the provider's schema option where supported, and validates and deserializes the response. JSON wrappers and common formatting mistakes are cleaned up. Invalid responses fall through to the next configured provider. Foundry Local receives the schema as an instruction and its result is validated in the SDK. Model support for native schemas varies.

Plain `QueryAsync("...")` returns text without imposing JSON. Ask for JSON in your prompt if you want it as text. `reply.AsJson()` optionally cleans that existing response without sending another request.

To attach images, use `await ai.QueryAsync<House>("Describe this house.", ["photo.jpg"])` or the plain `QueryAsync` overload.

Images support JPEG, PNG and WebP. Gemini and Grok CLI image requests use ACP, the CLI's native image-input interface. Each request starts a fresh process and session, preserving the instance's quota cache without carrying conversation history. Use a CLI version and model that support images. If image input is unavailable, the SDK tries the next configured provider.

For ACP image requests, typed schemas are included in the prompt and validated by the SDK. Image data travels through stdin, avoiding command-line size limits. The CLI may stage an attachment on disk, and can read matching attachment copies. Unrelated permission requests are declined. See [Antigravity ACP](https://antigravity.google/docs/cli/acp/) and [Grok CLI](https://docs.grok.com/build/cli/reference).

Local vision checks passed with Gemini 4 Hydrogen Low. Grok 4.7 accepted images but gave inconsistent color identification and sometimes timed out. Check your selected model's vision results before relying on them.

## Batches

Use the same client to submit work and retrieve results. Native batches use the **OpenAI, Claude and Gemini APIs**. If none is available or accepts the batch, the SDK runs items **one at a time through your configured providers**, including CLIs and local models. No extra setup is required for this fallback.

For native batches, add an `api` connection in `ai.json`, set its API key, and permit paid calls with `allowMetered` where required. CLI subscriptions do not pay for native API batches.

```csharp
var job = await ai.SubmitBatchAsync<House>(
[
    new("front", "Describe this house.", ["front.jpg"]),
    new("back", "Describe this house.", ["back.jpg"])
]);

// Check again later if the job is still processing.
var status = await ai.GetBatchStatusAsync(job);
if (status.IsCompleted)
{
    var results = await ai.GetBatchResultsAsync<House>(job);
    foreach (var item in results)
        Console.WriteLine(item.Response is { } response
            ? $"{item.Id}: {response.Data.Color}"
            : $"{item.Id}: {item.Error}");
}
```

Use a unique ID for each request. Results come back in your input order, with an ID and either `Response` or `Error`. Typed results use the same schema generation, JSON cleanup and validation as `QueryAsync<T>`. Omit `<House>` on both submission and retrieval for plain text.

For native jobs, save the returned `BatchJob` with `JsonSerializer` to resume after restarting your app using the original API account. The handle contains IDs and a schema, without prompts, images or credentials. `IsCompleted` includes failed, cancelled and expired jobs, so always check each result's `Error`.

When `job.IsIndividual` is true, submission waited for the individual requests to finish. Read their results from the **same client instance**. Results stay in that client's memory and cannot resume after a restart. Each item uses normal provider order, quota checks, cooldowns, typed validation and individual pricing. Failed items have an `Error`; later items still run.

Cancelling stops remaining individual requests. It does not undo completed calls or cancel an accepted native provider job.

| V1 limit | Behavior |
| --- | --- |
| Size | 1-1,000 requests and up to 16 MiB of input. Native encoded payloads must also fit 16 MiB. Images count toward this limit. |
| Providers | Try configured native batch APIs in JSON order, then fall back to configured individual providers |
| Submission rejected | Try the next configured batch-capable API, then individual requests |
| Submission outcome uncertain | Throw `BatchSubmissionException`. Check the provider before resubmitting to avoid duplicate charges. |
| No native batch available | Run individually. Normal billing permissions still apply. If no provider succeeds, return a per-item error. |
| Processing | Native jobs can take hours; check status yourself. Individual fallback runs sequentially during submission. No background polling or automatic item retry. |
| Results | Per-request errors are returned. Gemini uses inline submission and inline results. No automatic splitting or file cleanup. |

Native batch pricing can reduce costs compared with individual inference. **Individual fallback does not receive a batch discount.** See [OpenAI](https://developers.openai.com/api/docs/guides/batch), [Claude](https://platform.claude.com/docs/en/build-with-claude/batch-processing) and [Gemini](https://ai.google.dev/gemini-api/docs/batch-api) for current pricing, supported models, quotas and retention. Native batch quota is separate from normal inference quota. Token usage is reported when available; the SDK does not invent a dollar cost.

Provider prompt caching follows provider defaults. This batch feature adds no response cache or explicit prompt-cache controls. Batch protocols are covered by offline tests; paid live batch submissions have not been tested.

Batch logs track job IDs, request IDs, statuses and reported usage. Remote processing time and dollar costs are not estimated.

## Run and build

Requires the .NET 10 SDK.

```powershell
./build.ps1
dotnet run --project Herrick.AI.Sample
dotnet run --project Herrick.AI.Sample -- --quota
dotnet run --project Herrick.AI.Sample -- --test
dotnet pack Herrick.AI -c Release -o artifacts
```

Or open `Herrick.AI.slnx`, set `Herrick.AI.Sample` as startup and press F5. Submit an empty prompt to exit.

The tests run offline. Packages are built into `artifacts`. Add that folder as a local NuGet source to install `Herrick.AI` in another project.

`build.ps1` runs a Debug build of the solution. GitHub Actions runs the same script on pushes to `main` and pull requests.

Licensed under the [MIT License](LICENSE).
