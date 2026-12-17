# Herrick.AI

[![Release](https://github.com/aherrick/Herrick.AI/actions/workflows/release.yml/badge.svg?branch=main)](https://github.com/aherrick/Herrick.AI/actions/workflows/release.yml)

One .NET 11 client for the AI plans and keys you already have. It uses your plans first, in the order of your `ai.json`, moves on when one fails or runs out, and spends money only if you allow it.

## Quick start

```powershell
dotnet add package Herrick.AI
```

Install and sign in to the [providers](https://github.com/aherrick/Herrick.AI#providers) you want, then put an `ai.json` in your working directory or beside your executable:

```json
{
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

Gemini answers first. If it fails or has no allowance left, Grok answers. Create the client once and keep it, because it remembers which connections are used up until they reset. In ASP.NET Core, call `builder.Services.AddHerrickAI()` and take a `HerrickAI` in any constructor.

An app without an `ai.json` of its own uses the one [Herrick.AI.Desktop](https://github.com/aherrick/Herrick.AI#desktop-app) keeps in `%LOCALAPPDATA%\Herrick.AI`.

## Providers

| Entry | `cli`, on your plan | `api`, with your key | Install, then sign in |
| --- | --- | --- | --- |
| `gemini` | Antigravity CLI | Gemini API | `winget install Google.AntigravityCLI`, then `agy` |
| `grok` | Grok CLI | xAI API | `winget install xAI.GrokBuild`, then `grok login` |
| `openai` | Codex | OpenAI API | `winget install OpenAI.Codex`, then `codex login` |
| `claude` | Claude Code | Claude API | `winget install Anthropic.ClaudeCode`, then `claude auth login` |
| `copilot` | Copilot CLI | None | `winget install GitHub.Copilot`, then `copilot login` |
| `azureFoundry` | None | Your deployment | None |

`foundryLocal` and `ollama` run a model on this computer, for free. Name it, as in `"ollama": { "model": "qwen3-vl:8b" }`, and load it first: `winget install Microsoft.FoundryLocal`, then `foundry run <model>`, or `winget install -e --id Ollama.Ollama`, then `ollama run <model>`.

Reopen your terminal after installing. If Codex or Claude Code isn't on the PATH, the copy in its VS Code extension is used.

## How it chooses

- Only what's in `ai.json` is tried. Leave out a provider, or just its `cli` or `api`, to never use it.
- Every `cli` and local model goes first, top to bottom, then every `api`, top to bottom. Move an entry to change the order.
- The first valid answer wins. A connection that fails or runs out waits until the reset it reported, or for `cooldownSeconds`.
- An `api` in the file may spend: putting it there is the permission. A plan's paid overage, such as Codex credits, needs `allowPayAsYouGo`.
- When nothing can answer, `QueryAsync` throws `UnavailableException`. Set `ai.WaitForAvailability = true` to wait for a connection instead.

## Settings

```jsonc
{
  "allowPayAsYouGo": false,            // no plan runs into paid overage
  "claude": {
    "model": "claude-opus-5-5",
    "cli": { "reservePercent": 25 }    // keep a quarter of the plan for yourself
  },
  "azureFoundry": {
    "model": "gpt-6.1-sol",            // your deployment name
    "api": {
      "key": "${MY_FOUNDRY_KEY}",      // read from an environment variable
      "endpoint": "${MY_FOUNDRY_URL}",
      "monthlyBudget": 150
    }
  }
}
```

Claude Code answers first. When its plan is down to 25%, or it fails, Azure Foundry answers, up to $150 a month.

A setting on a `cli` or `api` replaces the same setting on its provider or at the top of the file. A misspelled setting stops the file from loading, and the error names it. `//` comments and trailing commas are fine. The [sample ai.json](https://github.com/aherrick/Herrick.AI/blob/main/ai.json) lists every setting with a comment.

| Setting | Where | Default | What it does |
| --- | --- | --- | --- |
| `model` | Provider, `cli`, `api` | Required | The model to ask for. For Azure Foundry, your deployment's name. |
| `effort` | Provider, `cli`, `api` | The provider's | A reasoning level as the provider names it, such as `low` or `high`. |
| `allowPayAsYouGo` | Top, `cli`, `api` | `false`, or `true` on an `api` | On a plan, use its paid overage once its allowance is used up. On an `api`, `false` keeps it in the file without using it. |
| `reservePercent` | Top, `cli` | `0` | How much of each plan window to keep for yourself, from 0 to 100. |
| `monthlyBudget` | `cli`, `api` | None | The most it may spend in a month, in US dollars. |
| `budgetResetsOn` | `cli`, `api` | `1` | The day of the month the budget starts over. |
| `key` | `api` | Required | The API key, usually `"${NAME}"`. An empty key skips the API. |
| `endpoint` | `azureFoundry`'s `api`, local models | The usual one | Azure Foundry's URL, ending in `/openai/v1/`, or a local server's. |
| `workspace` | `claude`'s `api` | None | The workspace, for a key that isn't scoped to one. |
| `price` | Provider, `cli`, `api` | Built in for some models | Dollars per million tokens, as `{ "input": 2, "output": 10, "cachedInput": 0.1 }`. |
| `cliPath` | `cli`, `foundryLocal` | On the PATH | The CLI to run, when it isn't the usual one. |
| `fetchQuota` | Top | `true` | Check the allowances that can be read for free before sending. |
| `timeoutSeconds` | Top | `300` | How long a connection gets to answer before the next is tried. |
| `cooldownSeconds` | Top | `300` | How long a connection waits after a failure that gave no reset time. |
| `logToFile` | Top | `false` | Write a daily log of attempts, tokens and allowances. Never prompts, answers or keys. |
| `logDirectory` | Top | `%LOCALAPPDATA%\Herrick.AI\logs` | Where the log goes. |

`${NAME}` works in `key`, `endpoint`, `workspace`, `cliPath` and `logDirectory`. It reads your environment variables each time, so a key set with `setx` works without a restart.

Prices are built in for `gpt-6.1-sol`, `gpt-5.6-luna`, `claude-opus-5-5` and `gemini-3.5-flash-lite`. A `monthlyBudget` needs a price for its model, and something to count what was spent: send prompts through [Herrick.AI.Desktop](https://github.com/aherrick/Herrick.AI#desktop-app), or set `ai.SpentThisMonth`. Otherwise the connection is skipped as `budget not tracked`. Only what goes through Herrick.AI is counted, so set the budget a little under what you have.

## Typed answers, images and streaming

```csharp
var house = await ai.QueryAsync<House>("Describe this house.", ["front.jpg"]);
Console.WriteLine(house.Data.Color);

record House(string Color);
```

The JSON schema is made from `House`. An answer that doesn't match it goes to the next connection. Images can be JPEG, PNG or WebP.

For instructions, labelled images or a JSON schema of your own, pass a `Prompt`:

```csharp
var prompt = new Prompt("Picture 1, from the street:", Part.Image("front.jpg"),
    "Picture 2, from the lake:", Part.Image("back.jpg"))
{
    Instructions = "You describe houses for a 3D game.",   // the system prompt
    Schema = File.ReadAllText("house.schema.json"),        // optional
};
var json = (await ai.QueryAsync(prompt)).AsJson();
```

To show an answer as it's written:

```csharp
var answer = ai.StreamAsync("Tell me about lighthouses.");
await foreach (var text in answer)
    Console.Write(text);
```

Failover works until the first piece arrives. A prompt with a schema uses `QueryAsync`, because JSON is checked whole.

Every result has `Usage` (tokens and cost), `Limits` (what the connection has left) and `Attempts` (every skip, failure and answer). `ai.GetAvailabilityAsync()` shows what each connection has left without sending a prompt.

## Batches

```csharp
var job = await ai.SubmitBatchAsync<House>(
[
    new("front", "Describe this house.", ["front.jpg"]),
    new("back", "Describe this house.", ["back.jpg"])
]);

var status = await ai.GetBatchStatusAsync(job);
if (status.IsCompleted)
    foreach (var item in await ai.GetBatchResultsAsync<House>(job))
        Console.WriteLine(item.Response?.Data.Color ?? item.Error);
```

The OpenAI, Claude and Gemini APIs take a batch for less money, and can take hours. Save the `BatchJob` with `JsonSerializer` to check on it after a restart. When none of them can take it, as when its `api` has a `monthlyBudget`, the items run one at a time through your other connections, at normal prices, and their results stay in that client. A batch holds up to 1,000 requests and 16 MiB.

## Desktop app

Herrick.AI.Desktop is a Windows tray app built on the SDK. It records usage, shows it on a dashboard at `http://localhost:7341`, and lets other apps and tools share your connections.

Download `Herrick.AI.Desktop-win-x64-Setup.exe`, or `Herrick.AI.Desktop-win-arm64-Setup.exe` for an Arm PC, from the [latest release](https://github.com/aherrick/Herrick.AI/releases/latest) and run it. It installs for you alone, with no administrator. The installer isn't signed, so Windows may warn about it: choose **More info**, then **Run anyway**. Right-click the tray icon to edit settings, check for updates or start with Windows.

From a .NET app, send prompts through it with `HerrickDesktop`, which works like `HerrickAI`:

```csharp
var ai = new HerrickDesktop("my-app") { WaitForAvailability = true };
var reply = await ai.QueryAsync("Hello!");
```

Your app's own `ai.json` goes with each prompt. Without one, the Desktop's answers. The dashboard shows the app's usage as `my-app`.

Any OpenAI-compatible tool can use `http://localhost:7341/v1`, with model `herrick-ai` and any key:

```powershell
Invoke-RestMethod http://localhost:7341/v1/chat/completions -Method Post -ContentType application/json `
  -Body '{"model":"herrick-ai","messages":[{"role":"user","content":"Hello"}]}'
```

Send an `X-Herrick-App` header to name your app on the dashboard, and an `X-Herrick-Settings` header with your `ai.json` on one line to use your app's connections. `GET /api/connections` lists every connection and what it has left. Tool calls aren't supported.

It listens only on this computer and never stores prompts or answers. To change its port, data folder or how often it checks allowances, set `Desktop__Port`, `Desktop__DataFolder` or `Desktop__PollMinutes` with `setx`, then restart it.

## Build and release

Needs the .NET 11 SDK.

```powershell
dotnet build
dotnet test --project Herrick.AI.Tests     # offline, so nothing is called or billed
dotnet run --project Herrick.AI.Sample     # try your ai.json. Add -- --quota to see what's left
dotnet run --project Herrick.AI.Desktop
```

To release, push to `main`, then run the **Release** workflow from the Actions tab. It runs the tests, then puts version 2.0.*run number* on nuget.org and the Desktop's installers on a GitHub release, where installed copies find their updates. For a bigger version, change `VERSION` in `release.yml`.

To add a provider, write one class in `Herrick.AI/Providers` that turns one prompt into one reply, like `ClaudeApi` and `ClaudeCli` in `Claude.cs`. Then add a line to `Provider.Create` and a property to `Settings`.

Licensed under the [MIT License](https://github.com/aherrick/Herrick.AI/blob/main/LICENSE).
