# Herrick.AI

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
using Microsoft.Extensions.AI;

using IChatClient ai = new HerrickChatClient();
var reply = await ai.GetResponseAsync("Hello!");
Console.WriteLine(reply.Text);
```

Gemini runs first. If it fails or has no allowance left, Grok runs next. Move a provider up or down in the file to change the sequence.

Reuse the client. Each prompt starts fresh. Quotas and cooldowns stay cached in memory.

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
| `enabled: false` | Disable that provider or mode. Omitted providers and modes are never tried. |
| Position in JSON | Top to bottom, including `local` and `api` within each provider. No priority numbers. |
| `model` / `effort` | Provider settings, optionally overridden inside a mode |
| `fetchQuota` | Enabled by default. Checks supported quotas before sending. |
| `logToFile` | Write diagnostics to a daily text file |
| `allowMetered` | Disabled by default. Enable to allow configured paid connections. |

For an API, set `api.keyEnv` to the name of an environment variable holding your key. Azure Foundry also needs `api.endpointEnv` pointing to an HTTPS endpoint ending in `/openai/v1/`, and `model` set to your deployment name. Check account billing and overage settings separately.

The supplied [ai.json](ai.json) keeps its enabled providers in this sequence of Gemini, Grok, Foundry Local, Codex. Move, disable or remove entries to choose your chain. The SDK stops at the first valid response.

For host configuration, use a `HerrickAI:Providers` array when sequence matters. Its list order is preserved.

## Usage, cache and logs

| Connection | Quota check |
| --- | --- |
| Codex, Gemini CLI, Grok CLI | Separate usage query, cached for up to 60 seconds |
| Claude Code and cloud APIs | Limits reported by earlier requests |
| Foundry Local and Ollama | Local model availability, no subscription quota |

Known exhausted connections wait until their reset. Unknown quota allows a normal attempt. A new client starts with an empty cache. Conversation history is never kept.

`reply.Usage` exposes reported tokens. `reply.GetRoutingDetails()` exposes attempts, costs and remaining quota when available.

Logs capture checks, skips, failures, successes, latency, usage and resets. They exclude prompts, answers and API keys. On Windows, find them under `%LOCALAPPDATA%\Herrick.AI\logs`. Missing usage stays unknown.

To read Codex allowance without sending a prompt, use `await HerrickAI.Create().GetCodexUsageAsync()`.

## Images, JSON and DI

| Need | Use |
| --- | --- |
| Image files | `await AiClient.Load().QueryAsync("Describe this.", ["photo.jpg"])` |
| JSON output | `await HerrickAI.Create().ChatAsync("Return a house.", ResponseFormat.Json)` |
| Read JSON | `reply.AsJson<House>()` or `reply.TryAsJson<House>(out var house)` |
| Schema-validated output | `await ai.GetResponseAsync<House>("Describe a house.")` |
| Dependency injection | `builder.Services.AddHerrickAI(builder.Configuration)` |

JSON cleanup handles fences, wrappers and common formatting errors. Conversion never sends another request. Typed schema validation can trigger failover. Images support JPEG, PNG and WebP, but the Gemini and Grok CLIs accept text only.

V1 accepts one user prompt per call, with optional images and instructions. Tools and conversation history are unsupported. Streaming output is buffered.

## Run and build

Requires the .NET 10 SDK.

```powershell
dotnet run --project Herrick.AI.Sample
dotnet run --project Herrick.AI.Sample -- --quota
dotnet run --project Herrick.AI.Sample -- --test
dotnet pack Herrick.AI -c Release -o artifacts
```

Or open `Herrick.AI.slnx`, set `Herrick.AI.Sample` as startup and press F5. Submit an empty prompt to exit.

The tests run offline. Packages are built into `artifacts`. Add that folder as a local NuGet source to install `Herrick.AI` in another project.
