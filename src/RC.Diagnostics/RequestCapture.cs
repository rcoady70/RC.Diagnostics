using System.Diagnostics;
using RC.Diagnostics.Wire;

namespace RC.Diagnostics;

/// <summary>Everything recorded for one request.</summary>
internal sealed class RequestCapture(object owner, int maxSpans)
{
    private static readonly AsyncLocal<RequestCapture?> CurrentCapture = new();

    private readonly List<WireSpan> spans = [];
    private readonly DateTime startedUtc = DateTime.UtcNow;
    private readonly long startedTimestamp = Stopwatch.GetTimestamp();
    private readonly TaskCompletionSource completed = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private int lastSpanId;
    private int dropped;
    private double durationMs;

    public static RequestCapture? Current
    {
        get => CurrentCapture.Value;
        set => CurrentCapture.Value = value;
    }

    /// <summary>The listener this belongs to. Stops two apps in one process (as in tests) recording each other's spans.</summary>
    public object Owner { get; } = owner;
    public string Id { get; } = Guid.NewGuid().ToString("N");
    public string Method { get; set; } = "";
    public string Route { get; set; } = "";
    public int Status { get; set; }
    public string? Error { get; set; }
    public Task Completed => completed.Task;

    public int NextSpanId() => Interlocked.Increment(ref lastSpanId);

    public double SinceStart(DateTime utc) => Math.Max(0, (utc - startedUtc).TotalMilliseconds);

    public void Add(WireSpan span)
    {
        lock (spans)
        {
            if (spans.Count < maxSpans) spans.Add(span);
            else dropped++;
        }
    }

    public void Complete()
    {
        durationMs = Stopwatch.GetElapsedTime(startedTimestamp).TotalMilliseconds;
        completed.TrySetResult();
    }

    public WireRequest Snapshot()
    {
        lock (spans)
        {
            var complete = completed.Task.IsCompleted;
            return new WireRequest
            {
                Id = Id,
                Method = Method,
                Route = Route,
                Status = Status,
                Error = Error,
                Complete = complete,
                DurationMs = Math.Round(
                    complete ? durationMs : Stopwatch.GetElapsedTime(startedTimestamp).TotalMilliseconds, 3),
                DroppedSpans = dropped,
                Spans = [.. spans],
            };
        }
    }
}
