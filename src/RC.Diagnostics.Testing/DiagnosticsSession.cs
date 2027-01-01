using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using RC.Diagnostics.Wire;

namespace RC.Diagnostics.Testing;

public sealed class DiagnosticsSessionOptions
{
    /// <summary>The app's <c>AccessKey</c>. Leave unset for an app in Development that doesn't have one.</summary>
    public string? AccessKey { get; set; }

    /// <summary>The app's <c>EndpointPath</c>, including any prefix a proxy adds.</summary>
    public string EndpointPath { get; set; } = DiagnosticsHeaders.DefaultPath;

    /// <summary>Names this run in the CSV, such as a build number, so that runs can be compared.</summary>
    public string RunId { get; set; } = DateTime.UtcNow.ToString("yyyyMMdd-HHmmss");
}

/// <summary>
/// Collates diagnostics from every call made through its clients, then saves them as CSV. Safe to use from many threads.
/// </summary>
public sealed class DiagnosticsSession(DiagnosticsSessionOptions? options = null)
{
    private const int ParallelFetches = 8;

    private readonly ConcurrentQueue<CallRecord> _calls = new();
    private readonly AsyncLocal<string?> _scenario = new();
    private int _lastCall;

    internal DiagnosticsSessionOptions Options { get; } = options ?? new();

    /// <summary>Creates a client whose calls are recorded. Keep it until the results are saved.</summary>
    public HttpClient CreateClient(Uri baseAddress) =>
        new(CreateHandler(new SocketsHttpHandler())) { BaseAddress = baseAddress };

    /// <summary>
    /// Creates a handler to add to a client of your own, such as
    /// <c>factory.CreateDefaultClient(session.CreateHandler())</c> with <c>WebApplicationFactory</c>.
    /// </summary>
    public DelegatingHandler CreateHandler(HttpMessageHandler? inner = null)
    {
        var handler = new RecordingHandler(this);
        if (inner is not null) handler.InnerHandler = inner;
        return handler;
    }

    /// <summary>Labels the calls made until the result is disposed.</summary>
    public IDisposable Scenario(string name)
    {
        var previous = _scenario.Value;
        _scenario.Value = name;
        return new Restore(() => _scenario.Value = previous);
    }

    /// <summary>
    /// Gets each call's complete results from the app, then writes <c>summary.csv</c>, <c>spans.csv</c> and
    /// <c>about-this-data.md</c>. Call it once all calls have finished.
    /// </summary>
    public async Task<DiagnosticsFiles> SaveAsync(string folder, CancellationToken cancellationToken = default)
    {
        var calls = _calls.OrderBy(call => call.Number).ToList();

        // Fetched now, not after each call, so that collecting results doesn't slow down what's being measured.
        await Parallel.ForEachAsync(
            calls.Where(call => call.Source == DataSource.Header),
            new ParallelOptions { MaxDegreeOfParallelism = ParallelFetches, CancellationToken = cancellationToken },
            async (call, token) => await call.FetchAsync(token));

        return await CsvReport.WriteAsync(folder, Options.RunId, calls, cancellationToken);
    }

    private sealed class Restore(Action action) : IDisposable
    {
        public void Dispose() => action();
    }

    private sealed class RecordingHandler(DiagnosticsSession session) : DelegatingHandler
    {
        private string Key => string.IsNullOrEmpty(session.Options.AccessKey)
            ? DiagnosticsHeaders.DefaultRequestValue : session.Options.AccessKey;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            request.Headers.Remove(DiagnosticsHeaders.Request);
            request.Headers.Add(DiagnosticsHeaders.Request, Key);

            var call = new CallRecord
            {
                Number = Interlocked.Increment(ref session._lastCall),
                Scenario = session._scenario.Value ?? "",
                StartedUtc = DateTime.UtcNow,
                Result = new WireRequest
                {
                    Method = request.Method.Method,
                    Route = RouteText.Normalise(request.RequestUri?.AbsolutePath ?? ""),
                },
            };
            session._calls.Enqueue(call);

            var started = Stopwatch.GetTimestamp();
            try
            {
                var response = await base.SendAsync(request, cancellationToken);
                call.ClientMs = Math.Round(Stopwatch.GetElapsedTime(started).TotalMilliseconds, 3);
                call.Result.Status = (int)response.StatusCode;
                ReadHeaders(call, response, request.RequestUri);
                return response;
            }
            catch (Exception ex)
            {
                call.ClientMs = Math.Round(Stopwatch.GetElapsedTime(started).TotalMilliseconds, 3);
                call.Result.Error = ex.GetType().Name;
                throw;
            }
        }

        private void ReadHeaders(CallRecord call, HttpResponseMessage response, Uri? uri)
        {
            if (!response.Headers.TryGetValues(DiagnosticsHeaders.Id, out var ids)) return;

            var id = ids.First();
            call.Source = DataSource.Header;
            call.Result.Id = id;
            if (response.Headers.TryGetValues(DiagnosticsHeaders.Route, out var routes)) call.Result.Route = routes.First();
            if (response.Headers.TryGetValues(DiagnosticsHeaders.Spans, out var spans))
            {
                try { call.Result.Spans = JsonSerializer.Deserialize<List<WireSpan>>(string.Join(",", spans)) ?? []; }
                catch (JsonException) { /* A proxy cut the header short. The endpoint may still have it all. */ }
            }

            if (uri is null) return;
            call.FetchAsync = async token =>
            {
                try
                {
                    using var fetch = new HttpRequestMessage(HttpMethod.Get, new Uri(uri, $"{session.Options.EndpointPath}/{id}"));
                    fetch.Headers.Add(DiagnosticsHeaders.Request, Key);
                    using var result = await base.SendAsync(fetch, token);
                    if (result.StatusCode != HttpStatusCode.OK) return;
                    if (await result.Content.ReadFromJsonAsync<WireRequest>(token) is { } full && full.Id == id)
                    {
                        call.Result = full;
                        call.Source = full.Complete ? DataSource.Full : DataSource.Partial;
                    }
                }
                catch (Exception ex) when (!token.IsCancellationRequested
                    && ex is HttpRequestException or JsonException or ObjectDisposedException or OperationCanceledException)
                {
                    // What the header gave is kept, and the CSV says so.
                }
            };
        }
    }
}

internal static class DataSource
{
    public const string None = "none";
    public const string Header = "header";
    public const string Partial = "partial";
    public const string Full = "full";
}

internal sealed class CallRecord
{
    public int Number { get; init; }
    public string Scenario { get; init; } = "";
    public DateTime StartedUtc { get; init; }
    public double ClientMs { get; set; }
    public string Source { get; set; } = DataSource.None;
    public WireRequest Result { get; set; } = new();
    public Func<CancellationToken, Task> FetchAsync { get; set; } = _ => Task.CompletedTask;
}
