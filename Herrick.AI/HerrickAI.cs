using Microsoft.Extensions.AI;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Herrick.AI;

public static class HerrickAI
{
    public static HerrickChatClient Create() => new();
    public static HerrickChatClient Create(IConfiguration configuration) => new(configuration);

    public static IServiceCollection AddHerrickAI(this IServiceCollection services, IConfiguration? configuration = null) =>
        services.AddSingleton<IChatClient>(_ => configuration == null ? Create() : Create(configuration));

    internal static AiClient Load(IConfiguration configuration)
    {
        var section = configuration.GetSection("HerrickAI");
        if (!section.Exists()) return AiClient.Load();
        var entries = section.GetSection("Providers").GetChildren().ToArray();
        if (entries.Length == 0)
            return new AiClient(section.Get<Settings>(o => o.ErrorOnUnknownConfiguration = true)
                ?? throw new ArgumentException("Empty HerrickAI settings."));

        if (section.GetSection("Routing").Exists())
            throw new ArgumentException("Routing strategies are unsupported. Put Providers in the desired attempt order.");

        var settings = new Settings
        {
            AllowMetered = section.GetValue("AllowMetered", false),
            FetchQuota = section.GetValue("FetchQuota", true),
            LogToFile = section.GetValue("LogToFile", false),
            LogDirectory = section["LogDirectory"],
            TimeoutSeconds = section.GetValue("TimeoutSeconds", 300),
            CooldownSeconds = section.GetValue("CooldownSeconds", 300),
            MaxOutputTokens = section.GetValue("MaxOutputTokens", 32000)
        };
        foreach (var entry in entries)
        {
            if (!entry.GetValue("Enabled", true)) continue;
            var (name, local, defaultModel) = entry["Type"]?.ToLowerInvariant() switch
            {
                "codex" => ("openai", true, "gpt-5.6-luna"),
                "claudecode" => ("claude", true, "opus"),
                "grokbuild" => ("grok", true, "grok-4.7"),
                "gemini" or "antigravity" => ("gemini", true, "gemini-4-hydrogen-low"),
                "ollama" => ("ollama", true, "auto"),
                "foundrylocal" => ("foundryLocal", true, "auto"),
                "azurefoundry" => ("azureFoundry", false, ""),
                "openai" => ("openai", false, "gpt-5.6-luna"),
                "claude" => ("claude", false, "claude-opus-5-5"),
                "geminiapi" => ("gemini", false, "gemini-3.5-flash-lite"),
                "grok" => ("grok", false, "grok-4.7"),
                _ => throw new ArgumentException($"Unknown HerrickAI provider at {entry.Path}.")
            };
            var model = entry["Model"] is null or "latest" ? defaultModel : entry["Model"]!;
            var effort = entry["Effort"] ?? "default";
            var funding = entry["Funding"] ?? (local ? "included" : "metered");
            var prefix = name == "azureFoundry" ? "FOUNDRY" : name.ToUpperInvariant();
            var api = local ? null : new ApiSettings(entry["KeyEnv"] ?? $"HERRICK_AI_{prefix}_KEY",
                entry["EndpointEnv"] ?? (name == "azureFoundry" ? "HERRICK_AI_FOUNDRY_V1" : null),
                funding, OverageBlocked: entry.GetValue("OverageBlocked", false));
            var cli = local ? new LocalSettings(entry["CliPath"], entry["Endpoint"], funding) : null;
            settings.AddInstance(name, new ProviderSettings(model, effort, Api: api, Local: cli),
                entry["Id"], entry["Endpoint"]);
        }
        return new AiClient(settings);
    }
}
