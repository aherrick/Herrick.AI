using Herrick.AI.Desktop.Api;
using Herrick.AI.Desktop.Data;
using Herrick.AI.Desktop.Services;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Herrick.AI.Desktop;

/// <summary>Where the app listens and keeps its files. Set in appsettings.json or on the command line.</summary>
sealed record DesktopOptions(string Url, string Folder, TimeSpan PollInterval, bool Tray);

/// <summary>
/// The local server behind the tray icon: the dashboard, its data and an OpenAI-compatible chat endpoint. It only
/// answers requests from this machine.
/// </summary>
static class Server
{
    public static WebApplication Build(string[] args)
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions
        {
            Args = args, ContentRootPath = AppContext.BaseDirectory
        });
        var section = builder.Configuration.GetSection("Desktop");
        var port = section.GetValue("Port", 7341);
        var folder = section["DataFolder"] is { Length: > 0 } custom ? custom : Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Herrick.AI");
        Directory.CreateDirectory(folder);
        var options = new DesktopOptions($"http://localhost:{port}/", folder,
            TimeSpan.FromMinutes(Math.Max(1, section.GetValue("PollMinutes", 5))), section.GetValue("Tray", true));

        builder.WebHost.UseUrls($"http://localhost:{port}");
        // Requests must name this machine, which stops a web page reaching the server through DNS rebinding.
        builder.Configuration["AllowedHosts"] = "localhost;127.0.0.1;[::1]";
        builder.Services.AddSingleton(options);
        builder.Services.AddSingleton(new UsageDb(Path.Combine(folder, "usage.db")));
        builder.Services.AddSingleton(services => new Gateway(SettingsFile(folder), services.GetRequiredService<UsageDb>()));
        builder.Services.AddSingleton<Poller>();
        builder.Services.AddHostedService(services => services.GetRequiredService<Poller>());

        var app = builder.Build();
        // Pages open in the browser can send requests here too. Only the dashboard's own may.
        app.Use((context, next) =>
        {
            var origin = context.Request.Headers.Origin.ToString();
            if (origin.Length == 0 || origin == $"{context.Request.Scheme}://{context.Request.Host}") return next(context);
            context.Response.StatusCode = StatusCodes.Status403Forbidden;
            return Task.CompletedTask;
        });
        app.MapDashboard();
        app.MapOpenAI();
        return app;
    }

    // The first run starts from the example ai.json that ships beside the app.
    static string SettingsFile(string folder)
    {
        var path = Path.Combine(folder, "ai.json");
        if (!File.Exists(path)) File.Copy(Path.Combine(AppContext.BaseDirectory, "ai.json"), path);
        return path;
    }
}
