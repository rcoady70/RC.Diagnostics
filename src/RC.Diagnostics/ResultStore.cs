using System.Collections.Concurrent;
using Microsoft.Extensions.Options;

namespace RC.Diagnostics;

/// <summary>Remembers the most recent requests so the endpoint can return them.</summary>
internal sealed class ResultStore(IOptions<DiagnosticsOptions> options)
{
    private readonly ConcurrentDictionary<string, RequestCapture> _captures = new();
    private readonly ConcurrentQueue<string> _order = new();

    public void Add(RequestCapture capture)
    {
        _captures[capture.Id] = capture;
        _order.Enqueue(capture.Id);
        while (_order.Count > options.Value.MaxStoredRequests && _order.TryDequeue(out var oldest))
        {
            _captures.TryRemove(oldest, out _);
        }
    }

    public RequestCapture? Find(string id) => _captures.GetValueOrDefault(id);
}
