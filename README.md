# RC.Diagnostics

Shows where each ASP.NET Core request spends its time: your own methods, EF Core queries and outgoing HTTP calls. Results come
back in response headers, and a test harness can collate them into CSV for an LLM to analyse. Needs .NET 10.

| Package | Add it to |
|---|---|
| `RC.Diagnostics` | the API |
| `RC.Diagnostics.Testing` | the test harness |

## Set up the API

```csharp
builder.Services.AddDiagnostics(builder.Configuration.GetSection("Diagnostics"));

var app = builder.Build();
app.UseDiagnostics(); // first, so it times the whole pipeline
```

```json
// appsettings.Development.json
{
  "Diagnostics": { "Enabled": true, "EnableEndpoint": true, "IncludeSql": true }
}
```

EF Core with PostgreSQL and `HttpClient` need no setup: the package listens to the events Npgsql and .NET already emit.

## Time a method

```csharp
public async Task<int> ScoreAsync(int supplierId)
{
    using var span = Diag.Span();          // named after the file and method: SupplierService.ScoreAsync
    ...
    span.Tag("documents", documents.Count); // optional
}

using (Diag.Span("parse policy")) { ... }  // part of a method, with a name of your choice

await Diag.MeasureAsync("call model", () => model.RunAsync(prompt)); // also records the exception type if it throws
```

To see which code ran a query, label it with EF Core's `TagWith("...")` or `TagWithCallSite()`. The label appears in the CSV.

## Collect results in a test harness

```csharp
var session = new DiagnosticsSession();
using var client = session.CreateClient(new Uri("http://localhost:5080"));

using (session.Scenario("load supplier"))
    await client.GetStringAsync("/suppliers/1");

await session.SaveAsync("diagnostics-results");
```

With `WebApplicationFactory`, use `factory.CreateDefaultClient(session.CreateHandler())`.

This writes three files:

- `summary.csv`: one row per operation on each route, with counts, average, p50, p95, maximum and repeated queries
- `spans.csv`: every request and every operation inside it
- `about-this-data.md`: explains the columns, and suggests a question to ask

Give the LLM `about-this-data.md` and `summary.csv` first. `spans.csv` can get large, so add it, or just the rows for the slow
routes, when you need the detail. If `IncludeSql` is on, `spans.csv` holds your SQL.

## What a caller gets

Only requests that send `X-Diag: 1` (or the access key) are recorded.

| Response header | Holds |
|---|---|
| `X-Diag-Id` | the ID to look up at `/_diagnostics/{id}` |
| `X-Diag-Route` | the route template |
| `X-Diag-Summary` | total time, and the count and time of each kind of operation |
| `X-Diag-Spans` | the operations as JSON: `i` ID, `p` parent, `k` kind, `n` name, `s` start, `d` duration, `e` error, `h` SQL ID |

Headers are sent before the response finishes and have a size limit, so they can miss things. `/_diagnostics/{id}` has the
complete result, and the harness uses it when `EnableEndpoint` is on.

## Options

| Option | Default | |
|---|---|---|
| `Enabled` | `false` | Turns everything on. |
| `AccessKey` | none | The value `X-Diag` must have. **Without one, diagnostics only work in Development.** |
| `EnableEndpoint` | `false` | Keeps recent results in memory and serves them at `EndpointPath`. |
| `EndpointPath` | `/_diagnostics` | |
| `IncludeSql` | `false` | Adds SQL text to the endpoint's results, never to headers. Parameter values aren't included. |
| `MaxHeaderLength` | `4096` | Characters in `X-Diag-Spans`. The slowest operations are kept. |
| `MaxSpansPerRequest` | `5000` | |
| `MaxStoredRequests` | `2000` | Results the endpoint remembers. Raise it for runs with more requests than this. |
| `AdditionalSources` | none | Other `ActivitySource` names to record. End one with `*` to match a prefix. |

Options are read at startup.

## Limits

- Results are kept in one process. With several instances behind a load balancer, the harness may ask the wrong one. It then
  uses the header data, and the CSV's `data_source` column says `header`.
- Database calls are recorded for Npgsql, and for any other source added to `AdditionalSources` that follows the OpenTelemetry
  database conventions. SQL Server isn't covered.
- To export your spans with OpenTelemetry, add the source `Diag.SourceName`.

## Build, test and pack

```powershell
dotnet test tests/RC.Diagnostics.Tests
dotnet pack -c Release -o artifacts

# Checks real EF Core queries. Only reads the built-in pg_tables view.
$env:DIAG_TEST_POSTGRES = "Host=localhost;Database=postgres;Username=...;Password=..."
dotnet test tests/RC.Diagnostics.EfCoreTests
```

To try the sample, run these in two terminals:

```powershell
dotnet run --project samples/SampleApi
dotnet run --project samples/SampleHarness
```
