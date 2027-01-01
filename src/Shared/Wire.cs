using System.Text.Json.Serialization;

namespace RC.Diagnostics.Wire;

// Compiled into both packages, so the harness doesn't need a reference to the server package.

internal static class DiagnosticsHeaders
{
    public const string Request = "X-Diag";
    public const string Id = "X-Diag-Id";
    public const string Route = "X-Diag-Route";
    public const string Summary = "X-Diag-Summary";
    public const string Spans = "X-Diag-Spans";
    public const string DefaultRequestValue = "1";
    public const string DefaultPath = "/_diagnostics";
}

internal static class SpanKind
{
    public const string Method = "method";
    public const string Db = "db";
    public const string Http = "http";
    public const string Other = "other";
}

/// <summary>One timed operation. Short JSON names keep the header small.</summary>
internal sealed class WireSpan
{
    [JsonPropertyName("i")] public int Id { get; set; }
    [JsonPropertyName("p")] public int? ParentId { get; set; }
    [JsonPropertyName("k")] public string Kind { get; set; } = SpanKind.Other;
    [JsonPropertyName("n")] public string Name { get; set; } = "";

    /// <summary>Milliseconds after the request started.</summary>
    [JsonPropertyName("s")] public double StartMs { get; set; }
    [JsonPropertyName("d")] public double DurationMs { get; set; }
    [JsonPropertyName("e")] public string? Error { get; set; }

    /// <summary>Identifies the SQL text, so repeated queries can be spotted without exposing it.</summary>
    [JsonPropertyName("h")] public string? Hash { get; set; }

    // The two below are only returned by the endpoint, never in a header.
    [JsonPropertyName("x")] public string? Detail { get; set; }
    [JsonPropertyName("t")] public Dictionary<string, string>? Tags { get; set; }
}

internal sealed class WireRequest
{
    public string Id { get; set; } = "";
    public string Method { get; set; } = "";
    public string Route { get; set; } = "";
    public int Status { get; set; }
    public double DurationMs { get; set; }
    public bool Complete { get; set; }
    public int DroppedSpans { get; set; }
    public string? Error { get; set; }
    public List<WireSpan> Spans { get; set; } = [];
}
