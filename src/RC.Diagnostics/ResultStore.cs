using System.Collections.Concurrent;
using Microsoft.Extensions.Options;

namespace RC.Diagnostics;

/// <summary>Remembers the most recent requests so the endpoint can return them.</summary>
internal sealed class ResultStore(IOptions<DiagnosticsOptions> options)
{
    private readonly ConcurrentDictionary<string, RequestCapture> captures = new();
    private readonly ConcurrentQueue<string> order = new();

    public void Add(RequestCapture capture)
    {
        captures[capture.Id] = capture;
        order.Enqueue(capture.Id);
        while (order.Count > options.Value.MaxStoredRequests && order.TryDequeue(out var oldest))
        {
            captures.TryRemove(oldest, out _);
        }
    }

    public RequestCapture? Find(string id) => captures.GetValueOrDefault(id);
}
