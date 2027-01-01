using System.Diagnostics;
using System.Runtime.CompilerServices;

namespace RC.Diagnostics;

/// <summary>
/// Times sections of code. Spans are standard .NET activities, so OpenTelemetry can export them too
/// (add the source named <see cref="SourceName"/>). When nothing is listening, a span costs next to nothing.
/// </summary>
public static class Diag
{
    public const string SourceName = "RC.Diagnostics";

    internal static readonly ActivitySource Source = new(SourceName);

    /// <summary>
    /// Starts a span that ends when disposed: <c>using var span = Diag.Span();</c>.
    /// Without a name, it's called after the file and method it's in, such as <c>SupplierService.Score</c>.
    /// </summary>
    public static DiagSpan Span(
        string? name = null,
        [CallerMemberName] string member = "",
        [CallerFilePath] string file = "")
    {
        return Source.HasListeners()
            ? new DiagSpan(Source.StartActivity(name ?? DefaultName(member, file)))
            : default;
    }

    /// <summary>Times <paramref name="action"/>, and records the exception type if it throws.</summary>
    public static T Measure<T>(string name, Func<T> action)
    {
        using var span = Span(name);
        try { return action(); }
        catch (Exception ex) { span.Fail(ex); throw; }
    }

    /// <inheritdoc cref="Measure{T}"/>
    public static async Task<T> MeasureAsync<T>(string name, Func<Task<T>> action)
    {
        using var span = Span(name);
        try { return await action().ConfigureAwait(false); }
        catch (Exception ex) { span.Fail(ex); throw; }
    }

    /// <inheritdoc cref="Measure{T}"/>
    public static async Task MeasureAsync(string name, Func<Task> action)
    {
        using var span = Span(name);
        try { await action().ConfigureAwait(false); }
        catch (Exception ex) { span.Fail(ex); throw; }
    }

    private static string DefaultName(string member, string file)
    {
        // The path is from the build machine, so either separator is possible whatever this runs on.
        var start = file.LastIndexOfAny(['/', '\\']) + 1;
        var end = file.IndexOf('.', start);
        var type = end > start ? file[start..end] : file[start..];
        return type.Length == 0 ? member : $"{type}.{member}";
    }
}

/// <summary>A running span. Dispose it to stop the clock.</summary>
public readonly struct DiagSpan : IDisposable
{
    private readonly Activity? _activity;

    internal DiagSpan(Activity? activity) => _activity = activity;

    /// <summary>
    /// Attaches a value, such as a row count. Tags are returned by the endpoint and saved in the CSV, so don't put secrets in them.
    /// </summary>
    public DiagSpan Tag(string key, object? value)
    {
        _activity?.SetTag(key, value);
        return this;
    }

    /// <summary>Marks the span as failed. Only the exception's type is recorded, not its message.</summary>
    public DiagSpan Fail(Exception exception)
    {
        _activity?.SetStatus(ActivityStatusCode.Error);
        _activity?.SetTag("error.type", exception.GetType().Name);
        return this;
    }

    public void Dispose() => _activity?.Dispose();
}
