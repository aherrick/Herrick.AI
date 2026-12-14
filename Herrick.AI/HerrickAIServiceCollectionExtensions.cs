using Herrick.AI;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Microsoft.Extensions.DependencyInjection;

/// <summary>Registers Herrick.AI with dependency injection, as in ASP.NET Core or a worker service.</summary>
public static class HerrickAIServiceCollectionExtensions
{
    /// <summary>
    /// Registers one shared <see cref="HerrickAI"/>, so a class can take it in its constructor. Its settings come from
    /// <paramref name="settingsPath"/>, or else from ai.json in the working directory or beside the app. They are read
    /// now, so a mistake in them stops the app at startup.
    /// </summary>
    public static IServiceCollection AddHerrickAI(this IServiceCollection services, string? settingsPath = null)
    {
        ArgumentNullException.ThrowIfNull(services);
        return services.AddHerrickAI(Settings.Load(settingsPath));
    }

    /// <summary>Registers one shared <see cref="HerrickAI"/> that uses these settings.</summary>
    public static IServiceCollection AddHerrickAI(this IServiceCollection services, Settings settings)
    {
        ArgumentNullException.ThrowIfNull(services);
        // Created now, so invalid connections also stop the app at startup.
        services.TryAddSingleton(new HerrickAI(settings));
        return services;
    }
}
