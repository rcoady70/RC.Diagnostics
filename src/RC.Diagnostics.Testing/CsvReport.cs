using System.Globalization;
using System.Text;
using RC.Diagnostics.Wire;

namespace RC.Diagnostics.Testing;

/// <summary>Where the results were saved.</summary>
/// <param name="Summary">One row per operation on each route, costliest first.</param>
/// <param name="Spans">One row for every request and every span.</param>
/// <param name="About">Explains the columns. Give it to the LLM with the CSV.</param>
public sealed record DiagnosticsFiles(string Summary, string Spans, string About);

internal static class CsvReport
{
    private const string RequestKind = "request";

    private sealed record Row(
        CallRecord Call, int SpanId, int? ParentId, int Depth, string Kind, string Name, double? StartMs, double? DurationMs,
        double? SelfMs, string? Error, int? Repeats, string? SqlId, string? Sql, Dictionary<string, string>? Tags);

    public static async Task<DiagnosticsFiles> WriteAsync(
        string folder, string runId, List<CallRecord> calls, CancellationToken cancellationToken)
    {
        Directory.CreateDirectory(folder);
        var files = new DiagnosticsFiles(
            Path.Combine(folder, "summary.csv"), Path.Combine(folder, "spans.csv"), Path.Combine(folder, "about-this-data.md"));
        var rows = calls.SelectMany(ToRows).ToList();

        await File.WriteAllTextAsync(files.Spans, Spans(runId, rows), cancellationToken);
        await File.WriteAllTextAsync(files.Summary, Summary(runId, rows), cancellationToken);
        await File.WriteAllTextAsync(files.About, About, cancellationToken);
        return files;
    }

    private static IEnumerable<Row> ToRows(CallRecord call)
    {
        var request = call.Result;
        var isFull = call.Source == DataSource.Full && request.DroppedSpans == 0;
        var byId = request.Spans.ToDictionary(span => span.Id);
        var children = request.Spans.ToLookup(span => span.ParentId is { } p && byId.ContainsKey(p) ? p : 0);
        var repeats = request.Spans.Where(span => span.Hash is not null)
            .CountBy(span => span.Hash!).ToDictionary();

        yield return new Row(call, 0, null, 0, RequestKind, "(request)", 0,
            isFull ? request.DurationMs : null,
            isFull ? SelfTime(0, request.DurationMs, children[0]) : null,
            request.Error, null, null, null, null);

        // Walked as a tree, so each span follows its parent.
        var stack = new Stack<(WireSpan Span, int Depth)>(children[0].OrderByDescending(s => s.StartMs).Select(s => (s, 1)));
        while (stack.TryPop(out var item))
        {
            var (span, depth) = item;
            yield return new Row(call, span.Id, span.ParentId is { } p && byId.ContainsKey(p) ? p : 0, depth, span.Kind, span.Name,
                span.StartMs, span.DurationMs,
                isFull ? SelfTime(span.StartMs, span.DurationMs, children[span.Id]) : null,
                span.Error, span.Hash is null ? null : repeats[span.Hash], span.Hash, span.Detail, span.Tags);
            foreach (var child in children[span.Id].OrderByDescending(s => s.StartMs)) stack.Push((child, depth + 1));
        }
    }

    /// <summary>Time not covered by any child. Children that overlap are only taken off once.</summary>
    internal static double SelfTime(double start, double duration, IEnumerable<WireSpan> children)
    {
        var end = start + duration;
        var covered = 0.0;
        var reached = start;
        foreach (var child in children.OrderBy(c => c.StartMs))
        {
            var from = Math.Max(child.StartMs, reached);
            var to = Math.Min(child.StartMs + child.DurationMs, end);
            if (to <= from) continue;
            covered += to - from;
            reached = to;
        }
        return Math.Round(Math.Max(0, duration - covered), 3);
    }

    private static string Spans(string runId, List<Row> rows)
    {
        var csv = new Csv("run_id", "scenario", "request_no", "started_utc", "method", "route", "status", "client_ms", "data_source",
            "span_id", "parent_id", "depth", "kind", "name", "start_ms", "duration_ms", "self_ms", "error",
            "query_repeats_in_request", "sql_id", "sql", "tags");
        foreach (var row in rows)
        {
            var request = row.Call.Result;
            csv.Add(runId, row.Call.Scenario, row.Call.Number, row.Call.StartedUtc.ToString("O"), request.Method, request.Route,
                request.Status == 0 ? null : request.Status, row.Kind == RequestKind ? row.Call.ClientMs : null, row.Call.Source,
                row.SpanId, row.ParentId, row.Depth, row.Kind, row.Name, row.StartMs, row.DurationMs, row.SelfMs, row.Error,
                row.Repeats, row.SqlId, row.Sql is null ? null : string.Join(' ', row.Sql.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)),
                row.Tags is null ? null : string.Join("; ", row.Tags.Select(tag => $"{tag.Key}={tag.Value}")));
        }
        return csv.ToString();
    }

    private static string Summary(string runId, List<Row> rows)
    {
        var csv = new Csv("run_id", "scenario", "method", "route", "kind", "name", "sql_id", "requests", "calls", "calls_per_request",
            "total_ms", "self_total_ms", "avg_ms", "p50_ms", "p95_ms", "max_ms", "max_query_repeats_in_request", "errors",
            "incomplete_requests");

        var routes = rows.GroupBy(row => (row.Call.Scenario, row.Call.Result.Method, row.Call.Result.Route));
        foreach (var route in routes.OrderByDescending(r => r.Where(x => x.Kind == RequestKind).Sum(x => x.DurationMs ?? 0)))
        {
            var requests = route.Count(row => row.Kind == RequestKind);
            var incomplete = route.Count(row => row.Kind == RequestKind && row.DurationMs is null);
            var operations = route.GroupBy(row => (row.Kind, row.Name, row.SqlId))
                .OrderBy(group => group.Key.Kind == RequestKind ? 0 : 1)
                .ThenByDescending(group => group.Sum(row => row.DurationMs ?? 0));
            foreach (var operation in operations)
            {
                var times = operation.Where(row => row.DurationMs is not null).Select(row => row.DurationMs!.Value).Order().ToList();
                var selfTimes = operation.Where(row => row.SelfMs is not null).Select(row => row.SelfMs!.Value).ToList();
                var calls = operation.Count();
                csv.Add(runId, route.Key.Scenario, route.Key.Method, route.Key.Route, operation.Key.Kind, operation.Key.Name,
                    operation.Key.SqlId, requests, calls, Math.Round((double)calls / requests, 2),
                    times.Count == 0 ? null : Math.Round(times.Sum(), 3),
                    selfTimes.Count == 0 ? null : Math.Round(selfTimes.Sum(), 3),
                    times.Count == 0 ? null : Math.Round(times.Average(), 3),
                    Percentile(times, 50), Percentile(times, 95), Percentile(times, 100),
                    operation.Max(row => row.Repeats), operation.Count(IsError), incomplete);
            }
        }
        return csv.ToString();
    }

    private static bool IsError(Row row) =>
        row.Error is not null || (row.Kind == RequestKind && row.Call.Result.Status >= 500);

    /// <summary>Nearest-rank percentile of sorted values.</summary>
    internal static double? Percentile(List<double> sorted, int percent) =>
        sorted.Count == 0 ? null : sorted[Math.Max(0, (int)Math.Ceiling(sorted.Count * percent / 100.0) - 1)];

    private sealed class Csv
    {
        private readonly StringBuilder _text = new();
        private readonly int _columns;

        public Csv(params string[] columns)
        {
            _columns = columns.Length;
            Add([.. columns]);
        }

        public void Add(params object?[] values)
        {
            if (values.Length != _columns) throw new InvalidOperationException("A CSV row doesn't match its header.");
            _text.AppendJoin(',', values.Select(Format)).Append('\n');
        }

        private static string Format(object? value)
        {
            var text = Convert.ToString(value, CultureInfo.InvariantCulture) ?? "";
            return text.AsSpan().IndexOfAny("\",\r\n") < 0 ? text : $"\"{text.Replace("\"", "\"\"")}\"";
        }

        public override string ToString() => _text.ToString();
    }

    private const string About = """
        # About this data

        Timings recorded by RC.Diagnostics while a test harness called an ASP.NET Core API. All times are in milliseconds.
        Start with `summary.csv`. Use `spans.csv` to see what happened inside one request.

        ## summary.csv
        One row per operation on each scenario and route. The slowest routes come first. Within a route, the `request` row
        comes first, then its operations by `total_ms`.

        - `kind`: `request` (the whole request), `method` (timed code), `db` (a database command), `http` (an outgoing call)
          or `other`.
        - `calls_per_request`: a high number for a `db` or `http` row suggests calls made in a loop.
        - `total_ms`: includes time in nested operations, so rows must not be added together.
        - `self_total_ms`: excludes nested operations. Use it to find where time is really spent. Calls that run in parallel
          each count in full, so the sum can be more than the request time.
        - `max_query_repeats_in_request`: the most times one request ran identical SQL. More than a few suggests an N+1 query.
        - `p95_ms`: means little when `calls` is below about 20.
        - `incomplete_requests`: requests on this route without complete data. Their timings are missing or partial.

        ## spans.csv
        One row per request (`span_id` 0) and one per operation inside it. Each operation comes after its parent.

        - `request_no` identifies a request. `parent_id` is the `span_id` of the operation that contains this one.
        - `start_ms`: time since the request started. Operations that overlap ran in parallel.
        - `client_ms`: time until the harness got the response headers. Much more than `duration_ms` suggests time spent on
          the network or waiting for the server to start the request.
        - `sql_id`: the same for identical SQL text. `sql` is only filled in when the API is set to include it.
        - `tags`: values added in code. `query_tag` is the label from EF Core's `TagWith` or `TagWithCallSite`.
        - `data_source`: `full` is complete. `header` and `partial` may be missing operations. `none` means the API
          returned no diagnostics.

        ## Keep in mind
        - The first requests after a start are slower, because code is compiled and connections are opened.
        - A `db` time covers running the command and reading its rows. An `http` time stops when the response headers arrive.
          A `request` row's self time is work that has no span
          of its own, such as serialisation and middleware.

        ## Suggested question
        Which operations would save the most time if improved? For each, give the evidence from the data, the likely cause
        and a suggested fix. Say where the data isn't enough to be sure, and where adding a span would help.
        """;
}
