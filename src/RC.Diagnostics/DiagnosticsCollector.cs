using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using RC.Diagnostics.Wire;
using Microsoft.Extensions.Options;

namespace RC.Diagnostics;

/// <summary>
/// Listens to .NET's own activities and files each one under the request it ran in. Requests that didn't ask for
/// diagnostics have no <see cref="RequestCapture"/>, so no activities are created for them.
/// </summary>
internal sealed partial class DiagnosticsCollector : IDisposable
{
    private const string CaptureKey = "rc.diagnostics.capture";

    private sealed record Tracked(RequestCapture Capture, int SpanId, int? ParentId);

    private readonly DiagnosticsOptions _options;
    private readonly ActivityListener _listener;

    public DiagnosticsCollector(IOptions<DiagnosticsOptions> options)
    {
        _options = options.Value;
        _listener = new ActivityListener
        {
            ShouldListenTo = source => IsWanted(source.Name),
            // AllData, not AllDataAndRecorded: an OpenTelemetry exporter's own sampling decision is left alone.
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => Sample(),
            SampleUsingParentId = (ref ActivityCreationOptions<string> _) => Sample(),
            ActivityStarted = OnStarted,
            ActivityStopped = OnStopped,
        };
        ActivitySource.AddActivityListener(_listener);
    }

    private bool IsWanted(string source) =>
        source is Diag.SourceName or "System.Net.Http" or "Npgsql"
        || _options.AdditionalSources.Any(wanted => wanted.EndsWith('*')
            ? source.StartsWith(wanted[..^1], StringComparison.Ordinal)
            : source == wanted);

    private ActivitySamplingResult Sample() =>
        ReferenceEquals(RequestCapture.Current?.Owner, this) ? ActivitySamplingResult.AllData : ActivitySamplingResult.None;

    private void OnStarted(Activity activity)
    {
        var capture = RequestCapture.Current;
        if (capture is null || !ReferenceEquals(capture.Owner, this)) return;

        int? parentId = null;
        for (var parent = activity.Parent; parent is not null; parent = parent.Parent)
        {
            if (parent.GetCustomProperty(CaptureKey) is Tracked tracked && ReferenceEquals(tracked.Capture, capture))
            {
                parentId = tracked.SpanId;
                break;
            }
        }
        activity.SetCustomProperty(CaptureKey, new Tracked(capture, capture.NextSpanId(), parentId));
    }

    private void OnStopped(Activity activity)
    {
        // Read from the activity rather than the current context, because it can be stopped on another thread.
        if (activity.GetCustomProperty(CaptureKey) is not Tracked tracked
            || !ReferenceEquals(tracked.Capture.Owner, this)) return;

        var span = new WireSpan
        {
            Id = tracked.SpanId,
            ParentId = tracked.ParentId,
            StartMs = Math.Round(tracked.Capture.SinceStart(activity.StartTimeUtc), 3),
            DurationMs = Math.Round(activity.Duration.TotalMilliseconds, 3),
            Error = GetError(activity),
        };

        if (activity.Source.Name == Diag.SourceName)
        {
            span.Kind = SpanKind.Method;
            span.Name = activity.DisplayName;
            foreach (var (key, value) in activity.TagObjects)
            {
                if (key == "error.type") continue;
                span.Tags ??= [];
                span.Tags[key] = Convert.ToString(value, System.Globalization.CultureInfo.InvariantCulture) ?? "";
            }
        }
        else if (activity.GetTagItem("db.system.name") is not null || activity.GetTagItem("db.system") is not null
            || activity.Source.Name == "Npgsql")
        {
            // Copy only these: Npgsql 8 and 9 also put the connection string in a tag.
            DescribeDb(activity, span);
        }
        else if (activity.Source.Name == "System.Net.Http")
        {
            DescribeHttp(activity, span);
        }
        else
        {
            span.Kind = SpanKind.Other;
            span.Name = activity.DisplayName;
        }

        tracked.Capture.Add(span);
    }

    private void DescribeDb(Activity activity, WireSpan span)
    {
        span.Kind = SpanKind.Db;
        var sql = (activity.GetTagItem("db.query.text") ?? activity.GetTagItem("db.statement")) as string;
        if (string.IsNullOrWhiteSpace(sql))
        {
            span.Name = activity.DisplayName;
            return;
        }

        span.Name = DescribeSql(sql);
        span.Hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(sql)), 0, 4).ToLowerInvariant();
        if (_options.IncludeSql) span.Detail = sql;
        if (GetQueryTag(sql) is { } tag) span.Tags = new() { ["query_tag"] = tag };
    }

    private static void DescribeHttp(Activity activity, WireSpan span)
    {
        span.Kind = SpanKind.Http;
        var method = activity.GetTagItem("http.request.method") as string;
        Uri.TryCreate(activity.GetTagItem("url.full") as string, UriKind.Absolute, out var uri);

        // The query string is left out because it can hold keys and personal data.
        span.Name = uri is { IsAbsoluteUri: true }
            ? $"{method} {uri.Authority}{RouteText.Normalise(uri.AbsolutePath)}"
            : activity.DisplayName;
    }

    private static string? GetError(Activity activity)
    {
        if (activity.GetTagItem("error.type") is { } type) return type.ToString();
        if (activity.Status == ActivityStatusCode.Error) return "error";

        // How Npgsql 8 and 9 report a failure. The description can be a message, so only a SQLSTATE code is used.
        if (activity.GetTagItem("otel.status_code") is "ERROR")
        {
            return activity.GetTagItem("otel.status_description") is string { Length: 5 } code
                && code.All(char.IsAsciiLetterOrDigit) ? code : "error";
        }
        return null;
    }

    /// <summary>The comment EF Core puts before a query for <c>TagWith</c> or <c>TagWithCallSite</c>.</summary>
    internal static string? GetQueryTag(string sql)
    {
        var lines = sql.Split('\n').Select(line => line.Trim())
            .TakeWhile(line => line.Length == 0 || line.StartsWith("--", StringComparison.Ordinal))
            .Select(line => line.TrimStart('-').Trim())
            .Where(line => line.Length > 0);
        var tag = string.Join(" | ", lines);
        return tag.Length > 0 ? tag : null;
    }

    /// <summary>Shortens SQL to something like <c>SELECT suppliers</c>. A label for grouping, not a parser.</summary>
    internal static string DescribeSql(string sql)
    {
        sql = SqlNoise().Replace(sql, " ");
        var verb = SqlVerb().Match(sql);
        if (!verb.Success) return "SQL";
        var table = SqlTable().Match(sql);
        var name = verb.Value.ToUpperInvariant();
        return table.Success ? $"{name} {table.Groups[1].Value.Replace("\"", "")}" : name;
    }

    // Comments and string literals, so that neither can end up in a name.
    [GeneratedRegex(@"--[^\n]*|/\*.*?\*/|'(?:[^']|'')*'", RegexOptions.Singleline)]
    private static partial Regex SqlNoise();

    [GeneratedRegex(@"[A-Za-z]+")]
    private static partial Regex SqlVerb();

    [GeneratedRegex(@"\b(?:FROM|INTO|UPDATE|CALL)\s+(?:ONLY\s+)?((?:""[^""]+""|[A-Za-z_]\w*)(?:\.(?:""[^""]+""|[A-Za-z_]\w*))?)",
        RegexOptions.IgnoreCase)]
    private static partial Regex SqlTable();

    public void Dispose() => _listener.Dispose();
}
