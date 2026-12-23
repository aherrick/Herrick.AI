using System.Text.Json;
using Herrick.AI.Desktop.Data;
using Microsoft.AspNetCore.Http;

namespace Herrick.AI.Desktop.Services;

/// <summary>
/// A HerrickAI client for each app, made from the settings that come with its requests. The clients share what they
/// learn about a connection set up the same way. Every attempt is saved to the database with the app that asked, and a
/// monthly budget counts what the database recorded for its connection, whichever app spent it.
/// </summary>
sealed class Gateway(UsageDb db)
{
    readonly Lock gate = new();
    // Each app's settings, as it last sent them, and the client made from them.
    readonly Dictionary<string, (string Json, HerrickAI Client)> apps = [];

    /// <summary>Raised when an app is new, or its settings have changed.</summary>
    public event Action? AppChanged;

    /// <summary>
    /// The client for the app that sent a request. Its name is in the X-Herrick-App header, and its settings, an ai.json
    /// on one line, in X-Herrick-Settings.
    /// </summary>
    /// <exception cref="ArgumentException">The app's settings are missing or can't be used. The message says why.</exception>
    public HerrickAI For(HttpRequest request)
    {
        var app = request.Headers["X-Herrick-App"].ToString();
        var json = request.Headers["X-Herrick-Settings"].ToString();
        if (json.Length == 0)
        {
            throw new ArgumentException("The app sent no settings. Put an ai.json beside it: the Desktop has none of its own.");
        }
        HerrickAI client;
        lock (gate)
        {
            if (apps.TryGetValue(app, out var known) && known.Json == json)
            {
                return known.Client;
            }
            try
            {
                var settings = Settings.Parse(json);
                client = apps.Values.FirstOrDefault().Client?.With(settings)
                    ?? new HerrickAI(settings) { SpentThisMonth = db.SpentThisMonth };
            }
            // It isn't valid settings, or it is and they can't be used, such as an AI with neither cli nor api.
            catch (Exception e) when (e is JsonException or ArgumentException)
            {
                throw new ArgumentException("The app's settings: " + e.Message, e);
            }
            client.OnAttempt = attempt => db.SaveAttempt(attempt, app);
            apps[app] = (json, client);
        }
        AppChanged?.Invoke();
        return client;
    }

    /// <summary>
    /// What the apps' connections have left. One that several apps use is listed once, with its newest reading.
    /// </summary>
    public async Task<IReadOnlyList<Availability>> GetAvailabilityAsync(bool refresh, CancellationToken ct)
    {
        HerrickAI[] clients;
        lock (gate)
        {
            clients = [.. apps.Values.Select(app => app.Client)];
        }
        var readings = await Task.WhenAll(clients.Select(client => client.GetAvailabilityAsync(refresh, ct)));
        return [.. readings.SelectMany(each => each).GroupBy(c => c.Route.Id).Select(same => same.MaxBy(c => c.CheckedAt)!)];
    }
}
