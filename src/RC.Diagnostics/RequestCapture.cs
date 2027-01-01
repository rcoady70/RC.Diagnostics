using System.Diagnostics;
using RC.Diagnostics.Wire;

namespace RC.Diagnostics;

/// <summary>Everything recorded for one request.</summary>
internal sealed class RequestCapture(object owner, int maxSpans)
{
    private static readonly AsyncLocal<RequestCapture?> CurrentCapture = new();

    private readonly List<WireSpan> _spans = [];
    private readonly DateTime _startedUtc = DateTime.UtcNow;
    private readonly long _startedTimestamp = Stopwatch.GetTimestamp();
    private readonly TaskCompletionSource _completed = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private int _lastSpanId;
    private int _dropped;
    private double _durationMs;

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
    public Task Completed => _completed.Task;

    public int NextSpanId() => Interlocked.Increment(ref _lastSpanId);

    public double SinceStart(DateTime utc) => Math.Max(0, (utc - _startedUtc).TotalMilliseconds);

    public void Add(WireSpan span)
    {
        lock (_spans)
        {
            if (_spans.Count < maxSpans) _spans.Add(span);
            else _dropped++;
        }
    }

    public void Complete()
    {
        _durationMs = Stopwatch.GetElapsedTime(_startedTimestamp).TotalMilliseconds;
        _completed.TrySetResult();
    }

    public WireRequest Snapshot()
    {
        lock (_spans)
        {
            var complete = _completed.Task.IsCompleted;
            return new WireRequest
            {
                Id = Id,
                Method = Method,
                Route = Route,
                Status = Status,
                Error = Error,
                Complete = complete,
                DurationMs = Math.Round(
                    complete ? _durationMs : Stopwatch.GetElapsedTime(_startedTimestamp).TotalMilliseconds, 3),
                DroppedSpans = _dropped,
                Spans = [.. _spans],
            };
        }
    }
}
