# Herrick.AI

[![Build](https://github.com/aherrick/Herrick.AI/actions/workflows/build.yml/badge.svg?branch=main)](https://github.com/aherrick/Herrick.AI/actions/workflows/build.yml)
[![Release](https://github.com/aherrick/Herrick.AI/actions/workflows/release.yml/badge.svg?branch=main)](https://github.com/aherrick/Herrick.AI/actions/workflows/release.yml)

One .NET 11 client for the AI plans and keys you already have. It uses your plans first, in the order of your JSON, moves on when one fails or runs out, and spends money only if you allow it.

## Quick start

```powershell
dotnet add package Herrick.AI
```

Install and sign in to the providers you want using the table below. Put this in `ai.json` in your working directory or beside your executable. An app without one uses the `ai.json` that [Herrick.AI.Desktop](https://github.com/aherrick/Herrick.AI#desktop-app) keeps in `%LOCALAPPDATA%\Herrick.AI`, so every app on the computer can share one.

```json
{
  "logToFile": true,
  "gemini": { "model": "gemini-4-hydrogen-low", "cli": {} },
  "grok": { "model": "grok-4.7", "cli": {} }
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
| GitHub Copilot | `winget install GitHub.Copilot` | `copilot login` |
| Foundry Local | `winget install Microsoft.FoundryLocal` | `foundry run qwen2.5-0.5b` |
| Ollama | `winget install -e --id Ollama.Ollama` | `ollama run <model>` |

`cli` runs a provider's CLI, which sends prompts to the cloud under your plan: Gemini, Grok, Codex, Claude Code and GitHub Copilot. If Codex or Claude Code isn't on the PATH, the copy in its VS Code extension is used, with the same sign-in.

Copilot has only a `cli`, and its `model` can be any model your Copilot plan offers, such as `claude-sonnet-5.5`. Each prompt runs the Copilot CLI with its tools turned off, in a folder of its own that is deleted afterwards, so your own Copilot sessions, plugins and instructions are left as they are. It uses the account you signed in with, or a GitHub token in `COPILOT_GITHUB_TOKEN`, `GH_TOKEN` or `GITHUB_TOKEN`.

`api` calls a provider's API with your API key, inside the `gemini`, `grok`, `openai`, `claude` or `azureFoundry` entry. Azure Foundry is separate from Foundry Local. Claude's API caches a prompt's instructions and schema for 5 minutes from each use, so an app that repeats them pays a quarter more for them once, then a tenth or less.

Foundry Local and Ollama run models on this computer. Name the model to use, as in `"ollama": { "model": "qwen3-vl:8b" }`, and load it first as in the table above. Ollama defaults to `http://localhost:11434`. A local server must be on this machine, and Ollama's cloud models aren't used.

## Configuration

```jsonc
{
  "allowPayAsYouGo": false,      // no plan runs into paid overage
  "claude": {
    "model": "claude-opus-5-5",
    "effort": "medium",
    "cli": { "reservePercent": 25 }   // keep a quarter of the plan for yourself
  },
  "azureFoundry": {
    "model": "gpt-6.1-sol",            // your deployment name
    "api": {
      "key": "${MY_FOUNDRY_KEY}",
      "endpoint": "${MY_FOUNDRY_URL}",
      "monthlyBudget": 150
    }
  }
}
```

Claude Code answers first. When its plan is down to 25%, or it fails, Azure Foundry answers, up to $150 a month.

| Setting | What it does |
| --- | --- |
| `cli` / `api` | How to reach Gemini, Grok, OpenAI, Claude, Copilot or Azure Foundry: its CLI, its API, or both |
| `foundryLocal` / `ollama` | A model on this computer: its `model`, and an `endpoint` or `cliPath` if it isn't the usual one |
| Add or remove an entry | What is in the file is tried. What isn't is never tried. There is no `enabled` setting. |
| Position in JSON | Every `cli` and local model top to bottom, then every `api` top to bottom. No priority numbers. |
| `model` / `effort` | On a provider, and inside its `cli` or `api` to use another. Omit `effort` for the provider's default. |
| `allowPayAsYouGo` | Off by default. Lets a plan run into its paid overage. Set it at the top for every `cli`, or in one `cli`. An `api` doesn't need it: being in the file lets it spend. Give an `api` `"allowPayAsYouGo": false` to keep it in the file without using it. |
| `reservePercent` | How much of a plan to keep for yourself, from 0 to 100. At the top for every CLI, or in one `cli`. |
| `monthlyBudget` | The most one `cli` or `api` may spend in a calendar month, in dollars. Needs a price, and on a `cli`, `allowPayAsYouGo`. |
| `price` | Dollars per million tokens, `input`, `output` and optionally `cachedInput`, on a provider or in its `cli` or `api`. Fills in a cost an answer didn't report. |
| `key` | An API's key. `"${MY_API_KEY}"` reads it from that environment variable. |
| `workspace` | Claude's `api` only: the workspace to use, such as `"wrkspc_01..."`, for a key that isn't scoped to one. Claude refuses such a key without it. |
| `cliPath` / `endpoint` | A CLI or server that isn't the usual one. Leave them out, or `null`, for the defaults. Azure Foundry needs its `endpoint`. |
| `fetchQuota` | On by default. Reads free allowance checks before sending. |
| `logToFile` / `logDirectory` | Write diagnostics to a daily text file, by default in `%LOCALAPPDATA%\Herrick.AI\logs` |
| `timeoutSeconds` / `cooldownSeconds` | Attempt timeout, and the wait after a failure that reported no reset |

`${NAME}` works in `key`, `endpoint`, `workspace`, `cliPath` and `logDirectory`. It is read each time it is used, from the app's environment, then on Windows from your user variables, so a key set with `setx` works without restarting anything. You can write a key itself instead, but then keep the file private. `ai.json` may have `//` comments and trailing commas.

What you already pay for always comes first. APIs, and a plan's paid overage, are tried only after every plan and local model has had its turn, however high they are in the file. Every `api` in the file may spend: writing it there is the permission, so leave out an API you don't want to pay for. A plan that bills overage once it runs out, such as Grok pay-as-you-go, Codex credits or Copilot's paid premium requests, counts as pay-as-you-go from that point: without `allowPayAsYouGo`, the SDK moves on instead. Check your account's billing and overage settings too.

A free-tier API key works like any other `api`. Herrick.AI can't tell it from a paid key, so its answers are counted at the model's list price where one is known.

`reservePercent` keeps part of a plan for your own use, as for chatting with Claude yourself. With `"reservePercent": 25`, a plan window with 25% or less left is skipped as `reserve reached` until that window resets, and the plan's paid overage is never used. It reads the percentages that Codex, Claude Code, Copilot, Gemini and Grok report.

A monthly budget caps what one connection spends, as when a monthly credit pays for it. It needs a price, because most APIs don't say what an answer cost. Herrick.AI knows the list prices of `gpt-6.1-sol`, `gpt-5.6-luna`, `claude-opus-5-5` and `gemini-3.5-flash-lite`, as of December 2026. Give a `price` for any other model, or to replace one of those. The client must also know what was spent this month: set `ai.SpentThisMonth`, or send prompts through [Herrick.AI.Desktop](https://github.com/aherrick/Herrick.AI#desktop-app), which records every answer's cost. Without either, a connection with a budget is skipped as `budget not tracked`. Once its spending reaches the budget, it is skipped as `monthly budget reached` until local midnight on the first of next month.

For Azure Foundry, `endpoint` is an HTTPS URL ending in `/openai/v1/`, and `model` is your deployment name.

Each AI answers at its own length: Herrick.AI sets no limit. Claude's API takes no prompt without one, so it asks for as much as the model can write, which it reads once from Claude's Models API.

The supplied [ai.json](https://github.com/aherrick/Herrick.AI/blob/main/ai.json) lists every provider and every setting, with `null` where the default applies, and comments on what each does. Out of the box nothing spends money: the paid APIs are commented out and the free-tier Gemini API waits for its key, so only the CLIs and local models run. Add, remove or move entries to choose your chain. Remove a provider to stop using it, or just its `cli` or `api` to stop that connection. The SDK stops at the first valid response.

## Allowances, cache and logs

| Connection | How the SDK knows what is left |
| --- | --- |
| Codex, Copilot, Gemini CLI, Grok CLI | A free usage check that sends no prompt. A reading is reused for 60 seconds, or until a reported reset passes. |
| Claude Code and cloud APIs | Reported with every answer and error: plan windows, rate-limit headers and `Retry-After` |
| Foundry Local and Ollama | No allowance, only whether a model is loaded |

An exhausted connection waits until the latest reset it reported. A failure without a reset waits `cooldownSeconds`. An unknown allowance allows a normal attempt. Allowances aren't estimated from tokens: plans report percentages of their windows, and API headers already report what is left after each call. Only a monthly budget counts dollars. A new client starts with an empty cache. Conversation history is never kept.

To see what is left without sending a prompt:

```csharp
foreach (var connection in await ai.GetAvailabilityAsync())
    Console.WriteLine($"{connection.Route.Id}: {connection.Status}"); // "available", "allowance exhausted", ...
```

Each entry also has its `Limits` (name, remaining, unit and reset time), `RetryAt` and `CheckedAt`. Pass `refresh: true` to run the free checks now. A dashboard can call it on a timer.

A limit's name is the same whichever provider reports it. A plan's window is named by its length, `5-hour`, `7-day` or `1-month`, with the models it covers after it when it covers only some, as in `7-day opus`. Prepaid credits are `credits`, and an API's rate limits are `requests`, `tokens`, `input tokens` and `output tokens`. Grok doesn't say how long its window is, so its window is `plan`.

| Status | Why a connection isn't tried |
| --- | --- |
| `allowance exhausted` | Its plan is used up until `RetryAt` |
| `reserve reached` | What's left is the `reservePercent` you keep, until the window resets |
| A failure, such as `HTTP 429` | It failed, and waits for the reset it reported, or `cooldownSeconds` |
| `pay-as-you-go not allowed` | It's an `api` with `"allowPayAsYouGo": false` |
| `key unavailable` | Its `key` is empty, as when its variable isn't set |
| `budget not tracked` / `monthly budget reached` | See the monthly budget above |

When nothing can take a prompt, `QueryAsync` throws `UnavailableException`, with every attempt and the earliest `RetryAt`. Set `ai.WaitForAvailability = true` to wait instead: the prompt is sent once a connection reopens, looking again at least hourly. It still throws when a connection was tried and failed, or when none will reopen by itself, such as one without a key. Cancel to stop waiting.

`reply.Usage` has the reported tokens and the cost: `CostUsd` when the connection bills, or `ApiEquivalentUsd`, what a plan's answer would have cost at API prices. A cost the provider didn't report comes from the connection's `price` or the model's built-in price, and stays unknown without either. `reply.Limits` exposes the answering connection's allowances. `reply.Attempts` lists every skip, failure and answer. Set `ai.OnAttempt` to receive each attempt as it happens, or `ai.CanUse` to veto a connection from your own code.

Logs capture checks, skips, failures, successes, latency, usage and resets. They exclude prompts, answers and API keys. On Windows, find them under `%LOCALAPPDATA%\Herrick.AI\logs`. Missing usage stays unknown.

## Typed responses and images

Use `QueryAsync<T>` to get a C# object from the same client.

```csharp
var house = await ai.QueryAsync<House>("Describe a red house.");
Console.WriteLine(house.Data.Color);

record House(string Color);
```

The SDK generates a JSON schema from `House`, sends it through the provider's schema option where supported, and validates and deserializes the response. JSON wrappers and common formatting mistakes are cleaned up. Invalid responses fall through to the next configured provider. Foundry Local receives the schema as an instruction and its result is validated in the SDK. Claude's API receives it as a tool it's asked to call, because its strict JSON output refuses number ranges and large schemas; what Claude passes the tool is the answer, validated the same way. As Claude Code does with its own schema tool, an answer that doesn't match goes back to Claude with what's wrong, and Claude calls the tool again, up to twice more; every answer's tokens are counted. A response that still doesn't match is a `schema mismatch` that names the first problem, as in `schema mismatch: /color: Value is "integer" but should be "string", not 42`. Model support for native schemas varies.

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

## Streaming

To show an answer while it is being written, read it with `StreamAsync`:

```csharp
var answer = ai.StreamAsync("Tell me about lighthouses.");
await foreach (var text in answer)
    Console.Write(text);
Console.WriteLine($" [{answer.Result.Route.Id}]");
```

It takes the same prompts and images as `QueryAsync`. Once the last piece is read, `answer.Result` is the whole answer, with its attempts. Failover works as usual until the first piece arrives. After that no other connection can take over, so a failure partway through throws `UnavailableException`. An answer can be read only once. JSON has to be checked whole, so a prompt with a schema uses `QueryAsync`.

The APIs, Claude Code, Copilot, Foundry Local and Ollama send their answers piece by piece. Codex and the Gemini and Grok CLIs send theirs as one piece when they finish.

## Batches

Use the same client to submit work and retrieve results. Native batches use the **OpenAI, Claude and Gemini APIs**. If none is available or accepts the batch, the SDK runs items **one at a time through your configured providers**, including CLIs and local models. No extra setup is required for this fallback.

For native batches, add an `api` connection in `ai.json` with its key. CLI subscriptions do not pay for native API batches. A batch's cost is known only later, so an API with a `monthlyBudget` doesn't take one: it is skipped as `budget can't limit a batch`, and the prompts run one at a time instead, each within the budget.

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

Native batch pricing can reduce costs compared with individual inference. **Individual fallback does not receive a batch discount.** See [OpenAI](https://developers.openai.com/api/docs/guides/batch), [Claude](https://platform.claude.com/docs/en/build-with-claude/batch-processing) and [Gemini](https://ai.google.dev/gemini-api/docs/batch-api) for current pricing, supported models, quotas and retention. Native batch quota is separate from normal inference quota. Native batch results report tokens when available, without a dollar cost.

Provider prompt caching follows provider defaults. This batch feature adds no response cache or explicit prompt-cache controls. Batch protocols are covered by the offline tests in `Herrick.AI.Tests`; paid live batch submissions have not been tested.

Batch logs track job IDs, request IDs, statuses and reported usage. Remote processing time and a native batch's dollar cost are not estimated.

## Desktop app

`Herrick.AI.Desktop` is a Windows tray app built on the SDK. It records usage in a small SQLite database, shows it on a local dashboard, and offers your connections to other tools through an OpenAI-compatible endpoint.

Download `Herrick.AI.Desktop-win-x64-Setup.exe` from the [latest release](https://github.com/aherrick/Herrick.AI/releases/latest), or `Herrick.AI.Desktop-win-arm64-Setup.exe` for an Arm PC, and run it. It installs for you alone, with .NET inside and no administrator, adds Herrick.AI to the Start menu and starts it. The installer isn't signed, so Windows may warn about it: choose **More info**, then **Run anyway**.

It updates only when you ask: right-click the tray icon and choose **Check for updates**. When there's a new version, it asks first, then downloads it, installs it and restarts. Otherwise a notification says you're up to date. Uninstall it from Windows Settings, under **Apps**. Your settings and history stay in the data folder.

Or run it from the source, which doesn't update itself:

```powershell
dotnet run --project Herrick.AI.Desktop
```

Click the tray icon to open the dashboard at `http://localhost:7341`. It shows the status, plan windows and monthly budget of each connection in the Desktop's own `ai.json`, then prompts, tokens and costs for the last 24 hours, 7 or 30 days, by app and by connection, answers per connection, and how each plan's allowance moved, with a chart for each window, such as 5-hour and 7-day. Its footer shows the version running and links to this page. Hover over the icon to see the version, and which of those connections can answer now and why the others can't. Right-click the icon for the version, which opens this page, or to edit settings, open the data folder, check for updates, or turn on **Start with Windows**, which starts the app when you sign in. It is set for your user only and needs no administrator. If you move or rebuild the app somewhere else, turn it off and on again.

From a .NET app, send prompts through the Desktop with `HerrickDesktop`, which is in the same package:

```csharp
var ai = new HerrickDesktop("my-app") { WaitForAvailability = true };
var house = await ai.QueryAsync<House>("Describe this house.", ["front.jpg"]);
Console.WriteLine($"{house.Data.Color}, from {house.Route.Id}");
```

It has the same `QueryAsync` and `StreamAsync` overloads and results as `HerrickAI`, attempts and `UnavailableException` included, and its `GetAvailabilityAsync` reads the connections your prompts go to. Give your app its own `ai.json`, in its working directory or beside it, and it goes with every request, so the Desktop answers with your app's connections. Without one, the Desktop's own `ai.json` answers. Write keys in the file as `${NAME}`, and the Desktop fills them in from your environment variables. The file is read for every prompt, so an edit applies to the next one. `SettingsPath` names another file, or `null` uses the Desktop's settings.

The dashboard shows the app's prompts as `my-app`. What the Desktop learns about a connection, such as a plan used up until its reset, counts for every app with that connection set up the same way. A `monthlyBudget` counts what its connection spent, whichever app spent it. When the Desktop isn't running, a prompt fails like one that nothing could take, so `WaitForAvailability` waits for the Desktop too.

Point any other OpenAI-compatible tool at `http://localhost:7341/v1`, with model `herrick-ai` and any API key. Each request goes through your connections with normal failover and is recorded.

```powershell
Invoke-RestMethod http://localhost:7341/v1/chat/completions -Method Post -ContentType application/json `
  -Body '{"model":"herrick-ai","messages":[{"role":"user","content":"Hello"}]}'
```

The conversation in each request becomes one fresh prompt. System and developer messages become its instructions. Images are accepted as data URLs and keep their place in the conversation. With `"stream": true`, the answer arrives piece by piece where the connection streams, as under [Streaming](#streaming), and the chunk that finishes it has the `herrick` object. A failure partway through ends the stream with an `error` chunk. A `json_object` or `json_schema` answer is checked whole, so it arrives as one chunk. `json_object` answers are cleaned like `AsJson()`, and a `json_schema` response format is enforced and checked like a `Prompt` schema. Tool calls are not supported.

Name your app in an `X-Herrick-App` header, such as `X-Herrick-App: my-app`, and the dashboard shows its prompts, tokens and costs on their own row. To answer with your app's own connections, send its `ai.json` as one line of JSON in an `X-Herrick-Settings` header. Besides OpenAI's fields, an answer has a `herrick` object: the `connection` that answered, its `model`, and every attempt with its status, tokens and cost.

| Status | What happened |
| --- | --- |
| `200` | A connection answered. |
| `503` | No connection could take the prompt, so nothing was sent. A `Retry-After` header says when one can. |
| `502` | The connections that tried it failed. |
| `400` | The request isn't one the endpoint supports, such as a tool call, or the app's `ai.json` isn't valid. |

A `503` or `502` lists the attempts in its `herrick` object too. A streamed request gets them the same way, because the stream starts only when the first piece arrives. To see what is left before sending anything, `GET http://localhost:7341/api/connections` lists every connection in the order tried, with its status, allowances, monthly budget and what it spent this month: the app's own, with an `X-Herrick-Settings` header. Add `?refresh=true` to check the free allowances first.

The app counts what each answer cost, so a `monthlyBudget` needs nothing more. It counts only what this app sends: when two computers use the same key, give each its own share of the budget.

| Setting | What it does |
| --- | --- |
| `Desktop:Port` | Where the dashboard and API listen, on this machine only. Default 7341. |
| `Desktop:PollMinutes` | How often allowances are checked, for free. Default 5. |
| `Desktop:DataFolder` | Holds `ai.json`, `usage.db` and the logs. Default `%LOCALAPPDATA%\Herrick.AI`. |
| `Desktop:Tray` | Set to `false` to run the server without the tray icon. |

Set them as environment variables for your user, such as `setx Desktop__Port 7400`, then restart the app. Or pass them when you start it, such as `--Desktop:Port=7400`. An update replaces the files beside the exe, so its `appsettings.json` isn't the place for them.

The first run copies the sample `ai.json` into the data folder. It answers apps that send no settings of their own. Edit that copy with **Edit settings**: it applies as soon as you save it, and the app keeps what it learned about connections still set up the same way. A save with a mistake changes nothing, and the tray says what's wrong. The database keeps one row per attempt, with the app that sent it, and per allowance reading, never prompts, images or answers. Only requests sent through the app are recorded. Apps that call the SDK directly keep their usage to themselves.

The server answers only requests addressed to this machine, and refuses requests from other web pages.

## Upgrading to 2.0.14

`maxOutputTokens` is gone: each AI answers at its own length. A file that still has it loads, and the setting does nothing, so you can take it out. Claude's `api` can name a `workspace`, for a key that isn't scoped to one.

## Upgrading to 2.0.13

An `api` in `ai.json` now runs without `allowPayAsYouGo`: being in the file is what lets it spend. Before, one without `"allowPayAsYouGo": true`, on it or at the top of the file, was skipped as `pay-as-you-go not allowed`. Take out any `api` you were keeping that way, or give it `"allowPayAsYouGo": false`. The top-level `allowPayAsYouGo` now decides only a plan's paid overage. Herrick.AI.Desktop's own `ai.json`, copied from the sample when it was installed, may list the Grok, OpenAI and Claude APIs: they run if their keys' variables are set.

## Upgrading from 1.x

Version 2 renames settings so they say what they do. An `ai.json` from 1.x doesn't load, and the error lists every change it needs, such as:

```text
ai.json has settings from Herrick.AI 1. Change them like this:
- allowMetered: rename it to allowPayAsYouGo.
- claude.local: rename it to cli.
- azureFoundry.api.keyEnv: replace it with "key": "${MY_FOUNDRY_KEY}".
```

Herrick.AI.Desktop shows the same list when it starts.

| 1.x | 2.0 |
| --- | --- |
| `local` in a cloud provider | `cli` |
| `local` in Foundry Local or Ollama | What was inside it, beside `model` |
| `allowMetered` | `allowPayAsYouGo` |
| `metered` | Removed. Every `api` is pay-as-you-go, and may spend because it's in the file. |
| `"keyEnv": "NAME"`, `"endpointEnv": "NAME"` | `"key": "${NAME}"`, `"endpoint": "${NAME}"` |
| `"model": "auto"` | The model's name |
| A `monthlyBudget` without `allowMetered` | Nothing on an `api`. On a `cli`, add `"allowPayAsYouGo": true` beside it |
| `Metered` and `AllowMetered` in code | `PayAsYouGo` and `AllowPayAsYouGo` |
| `LocalSettings` in code | `CliSettings`, or `LocalModelSettings` for Foundry Local and Ollama |

Connection ids follow the new names: `claude-local` is now `claude-cli`, and `ollama-local` is `ollama`. Herrick.AI.Desktop moves its usage history to the new ids the first time it starts.

## Run and build

Requires the .NET 11 SDK.

```powershell
dotnet build
dotnet run --project Herrick.AI.Sample
dotnet run --project Herrick.AI.Sample -- --quota
dotnet test --project Herrick.AI.Tests
dotnet run --project Herrick.AI.Desktop
dotnet publish Herrick.AI.Desktop -r win-x64
dotnet pack Herrick.AI -c Release -o artifacts
```

Or open `Herrick.AI.slnx`, set `Herrick.AI.Sample` as startup and press F5. Submit an empty prompt to exit. `--quota` prints every connection's availability.

The tests run offline: they stand in for each provider and signed-in CLI, so nothing is called or billed. `global.json` has `dotnet test` run them with Microsoft.Testing.Platform. `dotnet publish` puts the Desktop with .NET inside in `Herrick.AI.Desktop/bin/Release/net11.0-windows/win-x64/publish`, the folder a release packs into its installer; use `-r win-arm64` for an Arm PC. Packages are built into `artifacts`. Add that folder as a local NuGet source to install `Herrick.AI` in another project.

GitHub Actions builds the solution and runs the offline tests on Linux, on pushes to `main` and pull requests.

To release, push to `main`, then run the **Release** workflow from the Actions tab. Each run is a new version, 2.0 and the run's number, such as 2.0.5, for both the package and the Desktop. It runs the offline tests, then puts the package on nuget.org and the Desktop's installers on a GitHub release, made by [Velopack](https://velopack.io). Installed copies of the Desktop update from that release. For a bigger release, change 2.0 in `VERSION` at the top of `release.yml`.

## Code layout

`Herrick.AI` is the SDK, the NuGet package. `Herrick.AI.Desktop` is the tray app, `Herrick.AI.Sample` a console app to try your settings, and `Herrick.AI.Tests` the offline tests.

| In `Herrick.AI` | What it holds |
| --- | --- |
| `HerrickAI.cs`, `Connection.cs`, `Settings.cs` | The client and its failover, each connection's cooldown and allowance, and `ai.json` |
| `HerrickDesktop.cs` | The client that sends prompts through Herrick.AI.Desktop |
| `Models/` | What you pass in and get back: `Prompt`, `Result`, `ResultStream`, `Attempt`, `Availability`, `Limit` and batches, and the built-in prices |
| `Providers/` | One class per connection, grouped by vendor |
| `Transport/` | How providers are reached: HTTP and CLI processes (`Call`), streamed answers (`Streamed`), JSON-RPC over stdio, ACP and native batches |
| `Helpers/` | JSON repair, typed schemas, `${NAME}` variables and logs |

Every public type is in the `Herrick.AI` namespace, whichever folder it is in. `AddHerrickAI` is in `Microsoft.Extensions.DependencyInjection`, beside the other `Add...` methods, in `HerrickAIServiceCollectionExtensions.cs`.

To add a provider, write one class in `Providers` that turns one prompt into one reply and keeps no state. `ClaudeApi` and `ClaudeCli` in `Claude.cs` are examples.

- A cloud API derives from `ApiProvider` and supplies its URL, headers, request body and parser, and a `Streamed` that reads its streamed answer. Its rate-limit headers are read for it.
- A CLI derives from `Provider` and runs through `Call`, which strips API keys from its environment. If it can stream, pass each piece of text to `call.Write`. Implement `IQuotaCheck` if it can report its allowance without a prompt.
- Implement `IBatchApi` for a native batch API.

Then add one line to the table in `Provider.Create`, and a property to `Settings`.

Licensed under the [MIT License](https://github.com/aherrick/Herrick.AI/blob/main/LICENSE).
