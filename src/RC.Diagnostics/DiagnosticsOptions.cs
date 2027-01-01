using RC.Diagnostics.Wire;

namespace RC.Diagnostics;

public sealed class DiagnosticsOptions
{
    /// <summary>Turns everything on. Off by default.</summary>
    public bool Enabled { get; set; }

    /// <summary>
    /// The value callers must send in the <c>X-Diag</c> request header to get diagnostics. When not set, <c>X-Diag: 1</c>
    /// works, but only in the Development environment. Anywhere else, diagnostics stay off until a key is set.
    /// </summary>
    public string? AccessKey { get; set; }

    /// <summary>
    /// Keeps recent results in memory and serves them at <see cref="EndpointPath"/>/{id}. Headers are sent before a
    /// response finishes and have a size limit, so this is the only way to get complete results. Off by default.
    /// </summary>
    public bool EnableEndpoint { get; set; }

    public string EndpointPath { get; set; } = DiagnosticsHeaders.DefaultPath;

    /// <summary>
    /// Includes SQL text in the endpoint's results. It's never put in headers. Parameter values aren't included, but any
    /// values written into the SQL itself are. Off by default.
    /// </summary>
    public bool IncludeSql { get; set; }

    /// <summary>The most characters the spans header may hold. The slowest spans are kept when they don't all fit.</summary>
    public int MaxHeaderLength { get; set; } = 4096;

    /// <summary>The most spans recorded for one request. Later ones are counted but dropped.</summary>
    public int MaxSpansPerRequest { get; set; } = 5000;

    /// <summary>How many requests the endpoint remembers. The oldest are forgotten first.</summary>
    public int MaxStoredRequests { get; set; } = 2000;

    /// <summary>
    /// Other <see cref="System.Diagnostics.ActivitySource"/> names to record. End a name with <c>*</c> to match a prefix.
    /// </summary>
    public string[] AdditionalSources { get; set; } = [];
}
