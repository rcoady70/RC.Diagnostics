using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using RC.Diagnostics.Wire;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Options;

namespace RC.Diagnostics;

internal sealed class DiagnosticsMiddleware(
    RequestDelegate next, IOptions<DiagnosticsOptions> options, DiagnosticsCollector collector, ResultStore store)
{
    private static readonly TimeSpan CompletionWait = TimeSpan.FromSeconds(5);

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    private readonly DiagnosticsOptions _options = options.Value;
    private readonly byte[] _key = Encoding.UTF8.GetBytes(
        string.IsNullOrEmpty(options.Value.AccessKey) ? DiagnosticsHeaders.DefaultRequestValue : options.Value.AccessKey);

    public Task InvokeAsync(HttpContext context)
    {
        if (!IsAllowed(context)) return next(context);

        return _options.EnableEndpoint && context.Request.Path.StartsWithSegments(_options.EndpointPath, out var rest)
            ? SendResultAsync(context, rest.Value?.Trim('/') ?? "")
            : CaptureAsync(context);
    }

    private bool IsAllowed(HttpContext context)
    {
        var sent = context.Request.Headers[DiagnosticsHeaders.Request];
        return sent.Count == 1 && CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(sent[0] ?? ""), _key);
    }

    private async Task CaptureAsync(HttpContext context)
    {
        var capture = new RequestCapture(collector, _options.MaxSpansPerRequest) { Method = context.Request.Method };
        var path = (context.Request.PathBase + context.Request.Path).Value ?? "/";
        if (_options.EnableEndpoint) store.Add(capture);

        context.Response.OnStarting(() =>
        {
            Describe();
            AddHeaders(context.Response.Headers, capture.Snapshot(), _options.MaxHeaderLength);
            return Task.CompletedTask;
        });

        RequestCapture.Current = capture;
        try
        {
            await next(context);
        }
        catch (Exception ex)
        {
            capture.Error = ex.GetType().Name;
            throw;
        }
        finally
        {
            Describe();
            // Nothing has been sent yet if an exception got this far, so the server will turn it into a 500.
            if (capture.Error is not null && !context.Response.HasStarted) capture.Status = 500;
            capture.Complete();
        }

        void Describe()
        {
            // An exception handler clears the endpoint, so keep the route once it's known.
            if (context.GetEndpoint() is RouteEndpoint { RoutePattern.RawText: { } route })
            {
                capture.Route = "/" + route.TrimStart('/');
            }
            else if (capture.Route.Length == 0)
            {
                capture.Route = RouteText.Normalise(path);
            }
            capture.Status = context.Response.StatusCode;
        }
    }

    private async Task SendResultAsync(HttpContext context, string id)
    {
        context.Response.Headers.CacheControl = "no-store";
        var capture = store.Find(id);
        if (capture is null)
        {
            context.Response.StatusCode = StatusCodes.Status404NotFound;
            return;
        }

        // The caller can have the whole response just before the pipeline finishes unwinding.
        await Task.WhenAny(capture.Completed, Task.Delay(CompletionWait, context.RequestAborted));
        await context.Response.WriteAsJsonAsync(capture.Snapshot(), Json, context.RequestAborted);
    }

    internal static void AddHeaders(IHeaderDictionary headers, WireRequest request, int maxLength)
    {
        var kept = FitSpans(request.Spans, maxLength, out var json);

        headers[DiagnosticsHeaders.Id] = request.Id;
        // A route can hold characters that aren't allowed in a header, and setting one would break the response.
        if (request.Route.All(c => c is >= ' ' and <= '~')) headers[DiagnosticsHeaders.Route] = request.Route;
        headers[DiagnosticsHeaders.Summary] = string.Create(CultureInfo.InvariantCulture,
            $"total;ms={request.DurationMs}, {Total(SpanKind.Db)}, {Total(SpanKind.Http)}, {Total(SpanKind.Method)}, omitted;count={request.Spans.Count - kept + request.DroppedSpans}");
        headers[DiagnosticsHeaders.Spans] = json;

        string Total(string kind)
        {
            var spans = request.Spans.Where(s => s.Kind == kind).ToList();
            return string.Create(CultureInfo.InvariantCulture,
                $"{kind};count={spans.Count};ms={Math.Round(spans.Sum(s => s.DurationMs), 3)}");
        }
    }

    /// <summary>Keeps the slowest spans that fit. The JSON is plain ASCII, so it's safe as a header value.</summary>
    private static int FitSpans(List<WireSpan> spans, int maxLength, out string json)
    {
        var kept = new List<(int Id, string Json)>();
        var length = 2;
        foreach (var span in spans.OrderByDescending(s => s.DurationMs))
        {
            var text = JsonSerializer.Serialize(new WireSpan
            {
                Id = span.Id,
                ParentId = span.ParentId,
                Kind = span.Kind,
                Name = span.Name,
                StartMs = span.StartMs,
                DurationMs = span.DurationMs,
                Error = span.Error,
                Hash = span.Hash,
            }, Json);
            if (length + text.Length + 1 > maxLength) break;
            length += text.Length + 1;
            kept.Add((span.Id, text));
        }
        json = $"[{string.Join(',', kept.OrderBy(s => s.Id).Select(s => s.Json))}]";
        return kept.Count;
    }
}
