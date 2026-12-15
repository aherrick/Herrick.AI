using System.Collections.Concurrent;
using Herrick.AI.Desktop.Data;
using Microsoft.AspNetCore.Http;

namespace Herrick.AI.Desktop.Services;

/// <summary>
/// The HerrickAI clients: one from the Desktop's ai.json, for apps that send no settings, and one for each app's own
/// ai.json, made from it, so every client shares what it learns about a connection set up the same way. Every attempt
/// is saved to the database with the app that asked, and a monthly budget counts what the database recorded for its
/// connection, whichever app spent it.
/// </summary>
sealed class Gateway
{
    /// <summary>The header an app sends its own ai.json in, as one line of JSON.</summary>
    public const string SettingsHeader = "X-Herrick-Settings";
    /// <summary>The app whose request is being answered, from its X-Herrick-App header.</summary>
    public static readonly AsyncLocal<string?> App = new();

    readonly string settingsPath;
    readonly ConcurrentDictionary<string, HerrickAI> apps = new();

    public Gateway(string settingsPath, UsageDb db)
    {
        this.settingsPath = settingsPath;
        Client = new HerrickAI(Settings.Load(settingsPath))
        {
            OnAttempt = attempt => db.SaveAttempt(attempt, App.Value),
            SpentThisMonth = route => db.SpentThisMonth(route.Id)
        };
    }

    public string SettingsPath => settingsPath;
    /// <summary>The client for the Desktop's own ai.json.</summary>
    public HerrickAI Client { get; private set; }

    /// <summary>The client for the ai.json a request carries, or the Desktop's own when it carries none.</summary>
    /// <exception cref="System.Text.Json.JsonException">The app's ai.json isn't valid settings. The message says why.</exception>
    public HerrickAI For(HttpRequest request)
    {
        if (request.Headers[SettingsHeader].ToString() is not { Length: > 0 } json) return Client;
        // An app sends the same settings every time, so each version is read once. One that keeps changing them can't
        // fill the memory with clients.
        if (apps.Count > 100) apps.Clear();
        return apps.GetOrAdd(json, settings => Client.With(Settings.Parse(settings)));
    }

    /// <summary>
    /// Applies an edited ai.json, keeping what was learned about the connections still set up the same way. When the
    /// file is invalid, it throws and the current client stays.
    /// </summary>
    public void Reload() => Client = Client.With(Settings.Load(settingsPath));
}
