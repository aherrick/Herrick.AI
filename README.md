# Herrick.AI

[![Release](https://github.com/aherrick/Herrick.AI/actions/workflows/release.yml/badge.svg?branch=main)](https://github.com/aherrick/Herrick.AI/actions/workflows/release.yml)

One .NET 11 client for the AI plans and keys you already have. It uses your plans first, moves on when one fails or runs out, and spends money only if you allow it.

## Quick start

```powershell
dotnet add package Herrick.AI
```

Set up the [providers](https://github.com/aherrick/Herrick.AI#providers) you want, then put an `ai.json` beside your app:

```json
{
  "gemini": { "model": "gemini-4-hydrogen-low", "cli": {} },
  "ollama": { "model": "qwen3-vl:8b" }
}
```

```csharp
using Herrick.AI;

var ai = new HerrickAI();
var reply = await ai.QueryAsync("Hello!");
Console.WriteLine(reply.Text);
```

Gemini answers first. If it fails or runs out, Ollama answers. Create one client and keep it. In ASP.NET Core, use `builder.Services.AddHerrickAI()`.

## Providers

| Provider | Answers with | Set up |
| --- | --- | --- |
| `gemini` | Antigravity CLI, or the Gemini API | `winget install Google.AntigravityCLI`, then `agy` |
| `grok` | Grok Build, or the xAI API | `winget install xAI.GrokBuild`, then `grok login` |
| `openai` | Codex, or the OpenAI API | `winget install OpenAI.Codex`, then `codex login` |
| `claude` | Claude Code, or the Claude API | `winget install Anthropic.ClaudeCode`, then `claude auth login` |
| `copilot` | Copilot CLI | `winget install GitHub.Copilot`, then `copilot login` or `gh auth login` |
| `chatgpt` | chatgpt.com in your own Edge, through the [EdgeChat](https://github.com/aherrick/Herrick.AI/tree/main/EdgeChat) extension | Sign in at chatgpt.com in Edge, and load the `EdgeChat` folder unpacked |
| `azureFoundry` | Your Azure AI Foundry deployment | An API key and endpoint |
| `openaiCompatible` | Any API that works like OpenAI's, such as OpenRouter, DeepSeek, Groq or Mistral | An API key and its base URL |
| `foundryLocal` | A model on this computer | `winget install Microsoft.FoundryLocal`, then `foundry run <model>` |
| `ollama` | A model on this computer | `winget install -e --id Ollama.Ollama`, then `ollama run <model>` |

Give each provider a `model`. Add `"cli": {}` to use its CLI on your plan, and an `api` to use its API with your key. Foundry Local and Ollama need only the `model`, and cost nothing.

ChatGPT needs that folder too: `"chatgpt": { "model": "chatgpt", "extension": "C:\\code\\Herrick.AI\\EdgeChat" }`. Its prompts go one at a time to the same chat, in an Edge window of EdgeChat's own, which can stay minimized, and a new chat starts after one goes wrong. Add `"newChat": true` to start a new chat for every prompt. The model `chatgpt` is the one chosen on ChatGPT's page. To choose another, name it as the page does, such as `"model": "gpt-6.3-astra"`, and add an `effort`: `low` (Light there), `medium`, `high` or `xhigh` (Extra High).

### More than one account

Make `cli` a list, one for each plan, and give each one after the first a `home`, the folder its sign-in is in:

```jsonc
"claude": { "model": "claude-opus-5-5", "cli": [{}, { "home": "${USERPROFILE}\\.claude-accounts\\work" }] }
```

Sign in there once: `$env:CLAUDE_CONFIG_DIR = "$HOME\.claude-accounts\work"; claude auth login`. Codex uses `CODEX_HOME`, Grok `GROK_HOME` and Copilot `COPILOT_HOME`. A `cli` with no `home` uses the usual sign-in, or the folder that variable names where your app starts. Gemini has one sign-in per computer. An `api` can be a list of keys too.

An account goes by its folder: this one is `claude-cli-work` on the dashboard and in results, and the one with no `home` is `claude-cli`.

## How it chooses

- Only what's in `ai.json` is tried: every CLI and local model, top to bottom, then every API, top to bottom.
- The first good answer wins. A connection that fails or runs out waits until it resets.
- An `api` in the file may spend money. A plan's paid overage needs `"allowPayAsYouGo": true`.
- When nothing can answer, `QueryAsync` throws `UnavailableException`, or waits if `ai.WaitForAvailability` is `true`.

## Settings

```jsonc
{
  "claude": {
    "model": "claude-opus-5-5",
    "cli": { "reservePercent": 25 }    // keep a quarter of your plan for yourself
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

Claude Code answers until a quarter of its plan is left, then Azure answers, up to $150 a month. The [sample ai.json](https://github.com/aherrick/Herrick.AI/blob/main/ai.json) shows every setting. A setting on a `cli` or `api` replaces its provider's or the top's.

The same settings in C#, instead of an `ai.json`:

```csharp
var ai = new HerrickAI(new Settings
{
    Claude = new("claude-opus-5-5", Cli: [new(ReservePercent: 25)]),
    AzureFoundry = new("gpt-6.1-sol", Api: [new("${MY_FOUNDRY_KEY}", "${MY_FOUNDRY_URL}", MonthlyBudget: 150)]),
});
```

| Setting | Where | Default | What it does |
| --- | --- | --- | --- |
| `model` | Provider, `cli`, `api` | Required | The model to use. |
| `effort` | Provider, `cli`, `api` | The provider's | A reasoning level, such as `low` or `high`. |
| `key` | `api` | Required | The API key. `"${NAME}"` reads an environment variable. |
| `endpoint` | `api`, `foundryLocal`, `ollama` | The usual one | The URL of Azure Foundry, an OpenAI-compatible API or a local server. |
| `workspace` | `claude`'s `api` | None | For a key that isn't scoped to a workspace. |
| `batch` | `openai`'s, `claude`'s or `gemini`'s `api` | `false` | Sends each prompt to the [batch service](https://github.com/aherrick/Herrick.AI#batches), at half the price. |
| `allowPayAsYouGo` | Top, `cli`, `api` | `false`, or `true` on an `api` | Lets a plan use paid overage. `false` turns an `api` off. |
| `reservePercent` | Top, `cli` | `0` | How much of each plan window to keep for yourself. |
| `monthlyBudget` | `cli`, `api` | None | The most it may spend a month, in US dollars. |
| `budgetResetsOn` | `cli`, `api` | `1` | The day of the month the budget starts over. |
| `price` | Provider, `cli`, `api` | Built in for some models | Dollars per million tokens: `{ "input": 2, "output": 10 }`. |
| `cliPath` | `cli`, `foundryLocal` | On the PATH | The CLI to run. |
| `home` | `cli` | The CLI's usual folder | The folder its sign-in is in, for another account. |
| `fetchQuota` | Top | `true` | Check free allowances before sending. |
| `timeoutSeconds` | Top | `300` | How long a connection gets to answer. |
| `cooldownSeconds` | Top | `300` | How long a failed connection waits when it gave no reset time. |
| `logToFile` | Top | `false` | Write a daily log. It never holds prompts or keys, and holds an answer only when it couldn't be used, with why. |
| `logDirectory` | Top | `%LOCALAPPDATA%\Herrick.AI\logs` | Where the log goes. |

A `monthlyBudget` needs a price for its model, and [Herrick.AI.Desktop](https://github.com/aherrick/Herrick.AI#desktop-app) or `ai.SpentThisMonth` to count what was spent. The Desktop counts it by connection, such as `claude-api`, whichever app or key spent it, so a new key in an old connection's place starts with that connection's spending.

## Typed answers, images and streaming

```csharp
var house = await ai.QueryAsync<House>("Describe this house.", ["front.jpg"]);
Console.WriteLine(house.Data.Color);

record House(string Color);
```

The JSON schema is made from `House`, and an answer that doesn't match goes to the next connection. For instructions, labelled images or your own schema, pass a `Prompt`:

```csharp
var prompt = new Prompt("From the street:", Part.Image("front.jpg"), "From the lake:", Part.Image("back.jpg"))
{
    Instructions = "You describe houses for a 3D game.",
    Schema = File.ReadAllText("house.schema.json"),
};
var json = (await ai.QueryAsync(prompt)).AsJson();
```

To show an answer as it's written:

```csharp
await foreach (var text in ai.StreamAsync("Tell me about lighthouses."))
    Console.Write(text);
```

Every result has `Usage`, `Limits` and `Attempts`. `ai.GetAvailabilityAsync()` shows what each connection has left.

## Batches

Three APIs answer for half the price through their batch services:

| Provider | Batch |
| --- | --- |
| `openai` `api` | Yes, OpenAI's Batch API |
| `claude` `api` | Yes, Claude's Message Batches |
| `gemini` `api` | Yes, Gemini's Batch API |
| `grok`, `azureFoundry` and `openaiCompatible` APIs, every `cli`, `chatgpt`, `foundryLocal` and `ollama` | No: `batch` on one is refused |

Turn it on for an `api`:

```jsonc
"claude": { "model": "claude-opus-5-5", "api": { "key": "${MY_CLAUDE_KEY}", "batch": true } }
```

Each prompt then goes to the batch service on its own, and `QueryAsync` waits for the answer, checking once a minute. An answer can take minutes or hours, up to a day, so send more prompts at once to keep up.

## Desktop app

Herrick.AI.Desktop is a Windows tray app that sends your apps' prompts and shows what each one used, on a dashboard at `http://localhost:7341`. Get the installer from the [latest release](https://github.com/aherrick/Herrick.AI/releases/latest). Windows may warn that it isn't signed: choose **More info**, then **Run anyway**.

To send an app's prompts through it, use `HerrickDesktop` instead of `HerrickAI`:

```csharp
var ai = new HerrickDesktop("my-app");
```

The dashboard's **Sessions** view shows what's left on each plan, and the free resets saved up on Codex's, or for Claude a link to them on claude.ai, then every Claude Code, Codex and Copilot session on this PC, by folder or by how long ago it was active. The sessions that are open now come first, by folder, starting with any that wait for you. For Codex, that's only the ones at work, and for Copilot the ones at work or waiting for you. Next is what's unfinished: sessions that were cut off, such as by a restart, or were stopped by a limit or an error. Each stays there until you go on with it or press **Done**. Every session that isn't open has that button, and **Mark all as done** does it for the whole list, a folder or what you searched for. What's done isn't listed after a restart either. Pin a session to keep it above all others, and use the search box to find any session, however old. A notification says when Claude or Copilot waits for you, and when a limit or an error stops Claude.

**Open** goes back to a session in VS Code.

Click a card's title to close it, on either view. It then only shows what matters most on it, such as what's left on each plan, and stays closed until you open it again.

### Several Claude accounts

The Sessions view shows every Claude account you've signed in to with [a folder of its own](#more-than-one-account), in `~/.claude-accounts/work` or `~/.claude-work`, each with its login, its plan and what's left. The first **Open** then adds Herrick.AI's extension to VS Code, which asks once whether it may open links. The extension shows in the status bar which account a window uses. Point at it for every account's login and what's left, or click it to use another one, without reloading: the sessions open in the window go on with it from your next message. One that's still working, or that runs something in the background, moves by itself once that's done. It takes the place of the Multi-Account Switcher extension, so uninstall that if you have it.

To add an account, click the one in the status bar and choose **Add an account…**. Give it a name and sign in when your browser opens. The window then uses it, and it's in the list in your other windows too. If you don't finish, the list offers to sign in to it again. To remove an account, delete its folder, which also holds its sessions.

When a plan runs out, choose another account in the status bar and send your message again. Or on the dashboard, **Open on work** goes on with a session on another account. The session moves there, and you can move it back the same way.

Signing in takes the login that claude.ai has in your browser, so two accounts can end up with the same one. A notification tells you when they do. Switch accounts on claude.ai, then sign in again.

A Max or Ultra plan includes [API credit](https://platform.claude.com/docs/en/about-claude/api-credits-for-subscribers) each month, once you've claimed it on claude.ai's [Billing page](https://claude.ai/settings/billing), which the card links to. To see about how much is left, make an [Admin API key](https://platform.claude.com/docs/en/manage-claude/admin-api-keys) in the Claude Console organization it goes to, and put it in the environment variable `HERRICK_AI_CLAUDE_ADMIN_KEY`, or `HERRICK_AI_CLAUDE_ADMIN_KEY_WORK` for the account in the folder `work`. An [API key](https://platform.claude.com/docs/en/manage-claude/api-keys) whose scope is the whole organization works too. Anthropic reports what was spent some hours late, and shows the exact credit only on the Console's [Billing page](https://platform.claude.com/spending/billing).

If that page has another amount than your plan's usual $100 or $200, as after an upgrade, or another day, put both in `HERRICK_AI_CLAUDE_API_CREDIT`, such as `66.50 until 2027-03-09`. For the account in `work`, it's `HERRICK_AI_CLAUDE_API_CREDIT_WORK`. From that day on, the card counts with the usual amount again and renews on that day of each month.

The Desktop has no settings of its own: your app's `ai.json` goes with every prompt. For settings in C#, use `new HerrickDesktop("my-app", settings)`.

## Build and release

```powershell
dotnet build
dotnet test --project Herrick.AI.Tests     # offline, nothing is called or billed
dotnet run --project Herrick.AI.Sample     # try your ai.json
dotnet run --project Herrick.AI.Desktop
```

To release, push to `main`, then run the **Release** workflow in the Actions tab. It publishes the package to nuget.org and the Desktop's installers to a GitHub release.

To add a provider, write one class in `Herrick.AI/Providers`, like `Claude.cs`, then add it to `Provider.Create` and `Settings`.

Licensed under the [MIT License](https://github.com/aherrick/Herrick.AI/blob/main/LICENSE).
