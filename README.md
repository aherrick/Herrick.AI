# Herrick.AI

[![Build](https://github.com/aherrick/Herrick.AI/actions/workflows/build.yml/badge.svg?branch=main)](https://github.com/aherrick/Herrick.AI/actions/workflows/build.yml)

One .NET 10 client for the AI plans and keys you already have. It uses your plans first, in the order of your JSON, moves on when one fails or runs out, and spends money only if you allow it.

## Quick start

```powershell
dotnet add package Herrick.AI
```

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

In ASP.NET Core or a worker service, register it once and take it in any constructor:

```csharp
builder.Services.AddHerrickAI();            // ai.json, or AddHerrickAI("path/to/ai.json")

class Greeter(HerrickAI ai)
{
    public async Task<string> HelloAsync() => (await ai.QueryAsync("Hello!")).Text;
}
```

Both ways give you the same client: `new HerrickAI()` when you keep it yourself, as in a console app or an Azure Function, and `AddHerrickAI()` when the app's container hands it out. Settings are read at startup, so a mistake in `ai.json` stops the app right away.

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

`local` runs a CLI or local model server. Gemini, Grok, Codex and Claude CLIs send prompts to the cloud. Foundry Local and Ollama run local models. If Codex or Claude Code isn't on the PATH, the copy in its VS Code extension is used, with the same sign-in.

Cloud APIs use the `gemini`, `grok`, `openai`, `claude` or `azureFoundry` configuration key and need an API key. Azure Foundry is separate from Foundry Local.

For local servers, `"model": "auto"` selects an available model. Foundry requires a loaded model. Ollama defaults to `http://localhost:11434`.

## Configuration

| Setting | What it does |
| --- | --- |
| `local` / `api` | Configure either or both inside one provider object |
| Add or remove an entry | Configured providers and modes are active. Omitted providers and modes are never tried. |
| Position in JSON | Plans and local models top to bottom, including `local` and `api` within each provider. Then everything metered, top to bottom. No priority numbers. |
| `model` / `effort` | Provider settings, optionally overridden inside a mode. Omit `effort` for the provider's default. |
| `metered` | Whether a connection bills per use. `api` defaults to `true`, `local` to `false`. |
| `allowMetered` | Disabled by default. Enable to allow metered connections and a plan's paid overage. |
| `keyEnv` / `endpointEnv` | The environment variables that hold an API's key, and Azure Foundry's endpoint |
| `cliPath` / `endpoint` | A CLI or local server that isn't the usual one. Leave them out, or `null`, for the defaults. |
| `fetchQuota` | Enabled by default. Reads free allowance checks before sending. |
| `logToFile` / `logDirectory` | Write diagnostics to a daily text file, by default in `%LOCALAPPDATA%\Herrick.AI\logs` |
| `timeoutSeconds` / `cooldownSeconds` / `maxOutputTokens` | Attempt timeout, the wait after a failure that reported no reset, and the output cap |

For an API, set `api.keyEnv` to the name of an environment variable holding your key. API connections are metered, so they run only with `allowMetered`. For a free-tier key, set `"metered": false` on that `api` entry. A subscription that bills overage once its plan runs out, such as Grok pay-as-you-go or Codex credits, is metered from that point: with `allowMetered` off, the SDK moves on to the next connection instead. Azure Foundry also needs `api.endpointEnv` pointing to an HTTPS endpoint ending in `/openai/v1/`, and `model` set to your deployment name. Check account billing and overage settings separately.

What you already pay for always comes first. With `allowMetered` on, metered connections and a plan's paid overage are tried only after every plan and local model has had its turn, however high they are in the file.

The supplied [ai.json](ai.json) lists every provider and every setting, with `null` where the default applies. Out of the box, the metered APIs are off and the free-tier Gemini API waits for its key, so only the CLIs and local models run. Add, remove or move entries to choose your chain. Remove a provider to stop using it, or remove just its `local` or `api` entry to stop that connection. There is no `enabled` setting. The SDK stops at the first valid response.

## Allowances, cache and logs

| Connection | How the SDK knows what is left |
| --- | --- |
| Codex, Gemini CLI, Grok CLI | A free usage check that sends no prompt. A reading is reused for 60 seconds, or until a reported reset passes. |
| Claude Code and cloud APIs | Reported with every answer and error: plan windows, rate-limit headers and `Retry-After` |
| Foundry Local and Ollama | No allowance, only whether a model is loaded |

An exhausted connection waits until the latest reset it reported. A failure without a reset waits `cooldownSeconds`. An unknown allowance allows a normal attempt. Nothing is estimated from tokens or prices: plans report percentages of their windows, and API headers already report what is left after each call. A new client starts with an empty cache. Conversation history is never kept.

To see what is left without sending a prompt:

```csharp
foreach (var connection in await ai.GetAvailabilityAsync())
    Console.WriteLine($"{connection.Route.Id}: {connection.Status}"); // "available", "allowance exhausted", ...
```

Each entry also has its `Limits` (name, remaining, unit and reset time), `RetryAt` and `CheckedAt`. Pass `refresh: true` to run the free checks now. A dashboard can call it on a timer.

`reply.Usage` exposes reported tokens and costs. `reply.Limits` exposes the answering connection's allowances. `reply.Attempts` lists every skip, failure and answer. Set `ai.OnAttempt` to receive each attempt as it happens, or `ai.CanUse` to veto a connection from your own code, such as a spending ledger.

Logs capture checks, skips, failures, successes, latency, usage and resets. They exclude prompts, answers and API keys. On Windows, find them under `%LOCALAPPDATA%\Herrick.AI\logs`. Missing usage stays unknown.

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

## Instructions, labelled images and your own schema

When a string and a list of images isn't enough, pass a `Prompt`. Its text and images reach the model in your order, so each image can have its label right before it. A string converts to text.

```csharp
var prompt = new Prompt("Address: 12 Main St", "Picture 1, from the street:", Part.Image("front.jpg"),
    "Picture 2, from the lake:", Part.Image("back.jpg"))
{
    Instructions = "You describe houses for a 3D game.",
    Schema = File.ReadAllText("house.schema.json"),
};
var result = await ai.QueryAsync(prompt);
var house = JsonSerializer.Deserialize<House>(result.AsJson());
```

`Instructions` go out as the system prompt where the connection has one (the APIs, Claude Code and local servers) and before the prompt where it doesn't (Codex, and Gemini and Grok with images). Keep them the same from prompt to prompt, and providers that cache can reuse them.

`Schema` is a JSON schema you wrote, with its descriptions, enums and patterns. It is sent the same way as a typed schema, and every answer is checked against it: one that doesn't match counts as a failure, so the next connection is tried. Read the answer with `AsJson()`. For a schema made from a C# type instead, use `QueryAsync<T>(prompt)` and leave `Schema` out. A provider can refuse a schema it doesn't support; that also moves on to the next connection.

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
| Providers | Try configured native batch APIs in JSON order, ones that don't bill first, then fall back to configured individual providers |
| Submission rejected | Try the next configured batch-capable API, then individual requests |
| Submission outcome uncertain | Throw `BatchSubmissionException`. Check the provider before resubmitting to avoid duplicate charges. |
| No native batch available | Run individually. Normal billing permissions still apply. If no provider succeeds, return a per-item error. |
| Processing | Native jobs can take hours; check status yourself. Individual fallback runs sequentially during submission. No background polling or automatic item retry. |
| Results | Per-request errors are returned. Gemini uses inline submission and inline results. No automatic splitting or file cleanup. |

Native batch pricing can reduce costs compared with individual inference. **Individual fallback does not receive a batch discount.** See [OpenAI](https://developers.openai.com/api/docs/guides/batch), [Claude](https://platform.claude.com/docs/en/build-with-claude/batch-processing) and [Gemini](https://ai.google.dev/gemini-api/docs/batch-api) for current pricing, supported models, quotas and retention. Native batch quota is separate from normal inference quota. Token usage is reported when available; the SDK does not invent a dollar cost.

Provider prompt caching follows provider defaults. This batch feature adds no response cache or explicit prompt-cache controls. Batch protocols are covered by offline tests; paid live batch submissions have not been tested.

Batch logs track job IDs, request IDs, statuses and reported usage. Remote processing time and dollar costs are not estimated.

## Desktop app

`Herrick.AI.Desktop` is a Windows tray app built on the SDK. It records usage in a small SQLite database, shows it on a local dashboard, and offers your connections to other tools through an OpenAI-compatible endpoint.

```powershell
dotnet run --project Herrick.AI.Desktop
```

Click the tray icon to open the dashboard at `http://localhost:7341`. It shows each connection's status and plan windows, then prompts, tokens and costs for the last 24 hours, 7 or 30 days, answers per connection, and how each plan's allowance moved. Right-click the icon to check allowances now, edit or reload settings, open the data folder, or turn on **Start with Windows**, which starts the app when you sign in. It is set for your user only and needs no administrator. If you move or rebuild the app somewhere else, turn it off and on again.

Point any OpenAI-compatible tool at `http://localhost:7341/v1`, with model `herrick-ai` and any API key. Each request goes through your connections with normal failover and is recorded.

```powershell
Invoke-RestMethod http://localhost:7341/v1/chat/completions -Method Post -ContentType application/json `
  -Body '{"model":"herrick-ai","messages":[{"role":"user","content":"Hello"}]}'
```

The conversation in each request becomes one fresh prompt. System and developer messages become its instructions. Images are accepted as data URLs and keep their place in the conversation. A streaming request receives the whole answer as one chunk. `json_object` answers are cleaned like `AsJson()`, and a `json_schema` response format is enforced and checked like a `Prompt` schema. Tool calls are not supported.

| Setting in `appsettings.json` | What it does |
| --- | --- |
| `Desktop:Port` | Where the dashboard and API listen, on this machine only. Default 7341. |
| `Desktop:PollMinutes` | How often allowances are checked, for free. Default 5. |
| `Desktop:DataFolder` | Holds `ai.json`, `usage.db` and the logs. Default `%LOCALAPPDATA%\Herrick.AI`. |
| `Desktop:Tray` | Set to `false` to run the server without the tray icon. |

The first run copies the sample `ai.json` into the data folder. Edit that copy, then choose **Reload settings**. The database keeps one row per attempt and per allowance reading, never prompts, images or answers. Only requests sent through the app are recorded. Apps that call the SDK directly keep their usage to themselves.

The server answers only requests addressed to this machine, and refuses requests from other web pages.

## Run and build

Requires the .NET 10 SDK.

```powershell
dotnet build
dotnet run --project Herrick.AI.Sample
dotnet run --project Herrick.AI.Sample -- --quota
dotnet run --project Herrick.AI.Sample -- --test
dotnet run --project Herrick.AI.Desktop
dotnet pack Herrick.AI -c Release -o artifacts
```

Or open `Herrick.AI.slnx`, set `Herrick.AI.Sample` as startup and press F5. Submit an empty prompt to exit. `--quota` prints every connection's availability.

The tests run offline. Packages are built into `artifacts`. Add that folder as a local NuGet source to install `Herrick.AI` in another project.

GitHub Actions builds the solution and runs the offline tests on Linux, on pushes to `main` and pull requests.

## Code layout

| In `Herrick.AI` | What it holds |
| --- | --- |
| `HerrickAI.cs`, `Connection.cs`, `Settings.cs` | The client and its failover, each connection's cooldown and allowance, and `ai.json` |
| `Models/` | What you pass in and get back: `Prompt`, `Result`, `Attempt`, `Availability`, `Limit` and batches |
| `Providers/` | One class per connection, grouped by vendor |
| `Transport/` | How providers are reached: HTTP and CLI processes (`Call`), JSON-RPC over stdio, ACP and native batches |
| `Helpers/` | JSON repair, typed schemas and logs |

Every public type is in the `Herrick.AI` namespace, whichever folder it is in. `AddHerrickAI` is in `Microsoft.Extensions.DependencyInjection`, beside the other `Add...` methods, in `HerrickAIServiceCollectionExtensions.cs`.

To add a provider, write one class in `Providers` that turns one prompt into one reply and keeps no state. `ClaudeApi` and `ClaudeCli` in `Claude.cs` are examples.

- A cloud API derives from `ApiProvider` and supplies its URL, headers, request body and parser. Its rate-limit headers are read for it.
- A CLI derives from `Provider` and runs through `Call`, which strips API keys from its environment. Implement `IQuotaCheck` if it can report its allowance without a prompt.
- Implement `IBatchApi` for a native batch API.

Then add one line to the table in `Provider.Create`, and a property to `Settings`.

Licensed under the [MIT License](LICENSE).
