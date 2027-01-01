using System.Diagnostics;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace RC.Diagnostics.Tests;

/// <summary>A real server on a free port, with endpoints that behave in the ways the tests need.</summary>
internal sealed class TestApp : IAsyncDisposable
{
    // Emits what Npgsql does, so these tests don't need a database.
    private static readonly ActivitySource Npgsql = new("Npgsql");
    private readonly WebApplication app;

    public Uri Address => new(app.Urls.First());

    private TestApp(WebApplication app) => this.app = app;

    public static async Task<TestApp> StartAsync(Action<DiagnosticsOptions>? configure = null, string environment = "Development")
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = environment });
        builder.Logging.ClearProviders();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Services.AddHttpClient();
        builder.Services.AddDiagnostics(options =>
        {
            options.Enabled = true;
            options.EnableEndpoint = true;
            configure?.Invoke(options);
        });

        var app = builder.Build();
        app.UseDiagnostics();
        app.MapGet("/spans/{count:int}", async (int count) =>
        {
            using var outer = Diag.Span("outer");
            await Task.WhenAll(Enumerable.Range(0, count).Select(async i =>
            {
                using var inner = Diag.Span("inner").Tag("index", i);
                await Task.Delay(5);
            }));
        });
        app.MapGet("/queries/{count:int}", async (int count) =>
        {
            for (var i = 0; i < count; i++) await QueryAsync("-- label\n\nSELECT x FROM \"Things\" WHERE name = 'secret'");
        });
        app.MapGet("/failed-query", () =>
        {
            using var activity = Npgsql.StartActivity("db");
            activity?.SetTag("db.system.name", "postgresql").SetTag("db.query.text", "DELETE FROM things")
                .SetTag("error.type", "23503").SetStatus(ActivityStatusCode.Error, "secret message");
        });
        app.MapGet("/outgoing", async (HttpContext context, IHttpClientFactory clients) =>
            await clients.CreateClient().GetStringAsync($"http://{context.Request.Host}/spans/1?token=secret"));
        app.MapGet("/stream", async (HttpContext context) =>
        {
            await context.Response.WriteAsync("start");
            await context.Response.Body.FlushAsync();
            using var late = Diag.Span("late");
            await Task.Delay(30);
        });
        app.MapGet("/throws", void () => throw new InvalidOperationException("secret message"));
        app.MapGet("/measure", async () =>
        {
            try { await Diag.MeasureAsync("will fail", () => throw new TimeoutException()); }
            catch (TimeoutException) { }
        });
        app.MapGet("/is-recording", () =>
        {
            using var activity = Npgsql.StartActivity("db");
            return activity is not null;
        });

        await app.StartAsync();
        return new TestApp(app);
    }

    private static async Task QueryAsync(string sql)
    {
        using var activity = Npgsql.StartActivity("db");
        activity?.SetTag("db.system.name", "postgresql").SetTag("db.query.text", sql)
            .SetTag("db.connection_string", "Password=secret");
        await Task.Delay(1);
    }

    public async ValueTask DisposeAsync() => await app.DisposeAsync();
}
