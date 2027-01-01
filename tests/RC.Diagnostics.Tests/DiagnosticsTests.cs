using System.Net;
using System.Text.Json;
using RC.Diagnostics.Testing;

namespace RC.Diagnostics.Tests;

public sealed class DiagnosticsTests
{
    private static async Task<HttpResponseMessage> GetAsync(TestApp app, string path, string? key = "1")
    {
        using var client = new HttpClient();
        using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(app.Address, path));
        if (key is not null) request.Headers.Add("X-Diag", key);
        return await client.SendAsync(request);
    }

    private static string Header(HttpResponseMessage response, string name) => string.Join(",", response.Headers.GetValues(name));

    private static async Task<JsonElement> FullResultAsync(TestApp app, HttpResponseMessage response)
    {
        var result = await GetAsync(app, $"/_diagnostics/{Header(response, "X-Diag-Id")}");
        Assert.Equal(HttpStatusCode.OK, result.StatusCode);
        return JsonDocument.Parse(await result.Content.ReadAsStringAsync()).RootElement;
    }

    private static List<JsonElement> Spans(JsonElement result) => [.. result.GetProperty("spans").EnumerateArray()];

    [Fact]
    public async Task Headers_hold_the_spans_and_totals()
    {
        await using var app = await TestApp.StartAsync();
        var response = await GetAsync(app, "/spans/2");

        Assert.Contains("method;count=3;", Header(response, "X-Diag-Summary"));
        var spans = JsonDocument.Parse(Header(response, "X-Diag-Spans")).RootElement.EnumerateArray().ToList();
        Assert.Equal(3, spans.Count);
        var outer = spans.Single(s => s.GetProperty("n").GetString() == "outer").GetProperty("i").GetInt32();
        Assert.True(spans.Where(s => s.GetProperty("n").GetString() == "inner").All(s => s.GetProperty("p").GetInt32() == outer));
    }

    [Fact]
    public async Task Nothing_is_recorded_or_returned_unless_asked_for()
    {
        await using var app = await TestApp.StartAsync();
        var response = await GetAsync(app, "/is-recording", key: null);

        Assert.Equal("false", await response.Content.ReadAsStringAsync());
        Assert.False(response.Headers.Contains("X-Diag-Id"));
    }

    [Fact]
    public async Task Outside_development_a_key_is_needed()
    {
        await using var noKey = await TestApp.StartAsync(environment: "Production");
        Assert.False((await GetAsync(noKey, "/spans/1")).Headers.Contains("X-Diag-Id"));

        await using var withKey = await TestApp.StartAsync(o => o.AccessKey = "letmein", "Production");
        Assert.False((await GetAsync(withKey, "/spans/1")).Headers.Contains("X-Diag-Id"));
        var response = await GetAsync(withKey, "/spans/1", "letmein");
        Assert.True(response.Headers.Contains("X-Diag-Id"));

        var id = Header(response, "X-Diag-Id");
        Assert.Equal(HttpStatusCode.NotFound, (await GetAsync(withKey, $"/_diagnostics/{id}")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await GetAsync(withKey, $"/_diagnostics/{id}", "letmein")).StatusCode);
    }

    [Fact]
    public async Task The_endpoint_is_off_unless_enabled()
    {
        await using var app = await TestApp.StartAsync(o => o.EnableEndpoint = false);
        var response = await GetAsync(app, "/spans/1");
        Assert.Equal(HttpStatusCode.NotFound, (await GetAsync(app, $"/_diagnostics/{Header(response, "X-Diag-Id")}")).StatusCode);
    }

    [Fact]
    public async Task Work_done_after_the_headers_are_sent_is_in_the_full_result()
    {
        await using var app = await TestApp.StartAsync();
        var response = await GetAsync(app, "/stream");

        Assert.DoesNotContain("late", Header(response, "X-Diag-Spans"));
        var result = await FullResultAsync(app, response);
        Assert.True(result.GetProperty("complete").GetBoolean());
        Assert.Equal("late", Spans(result).Single().GetProperty("n").GetString());
    }

    [Fact]
    public async Task Queries_are_named_and_sql_stays_out_unless_included()
    {
        await using var app = await TestApp.StartAsync();
        var response = await GetAsync(app, "/queries/3");
        var result = await FullResultAsync(app, response);

        Assert.Equal(3, Spans(result).Count);
        Assert.True(Spans(result).All(s => s.GetProperty("n").GetString() == "SELECT Things" && s.GetProperty("k").GetString() == "db"));
        Assert.Equal("label", Spans(result)[0].GetProperty("t").GetProperty("query_tag").GetString());
        Assert.DoesNotContain("secret", result.ToString());

        await using var withSql = await TestApp.StartAsync(o => o.IncludeSql = true);
        response = await GetAsync(withSql, "/queries/1");
        Assert.DoesNotContain("secret", Header(response, "X-Diag-Spans"));
        var full = (await FullResultAsync(withSql, response)).ToString();
        Assert.Contains("name = ", full);
        Assert.DoesNotContain("Password", full);
    }

    [Fact]
    public async Task Errors_are_recorded_without_their_messages()
    {
        await using var app = await TestApp.StartAsync();

        var failedQuery = await FullResultAsync(app, await GetAsync(app, "/failed-query"));
        Assert.Equal("23503", Spans(failedQuery).Single().GetProperty("e").GetString());
        Assert.DoesNotContain("secret", failedQuery.ToString());

        var measured = await FullResultAsync(app, await GetAsync(app, "/measure"));
        Assert.Equal("TimeoutException", Spans(measured).Single().GetProperty("e").GetString());

        var folder = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        var session = new DiagnosticsSession();
        using var client = session.CreateClient(app.Address);
        Assert.Equal(HttpStatusCode.InternalServerError, (await client.GetAsync("/throws")).StatusCode);
        await session.SaveAsync(folder);
        var request = ReadCsv(Path.Combine(folder, "spans.csv")).Single();
        Assert.Equal("500", request["status"]);
        Directory.Delete(folder, true);
    }

    [Fact]
    public async Task Outgoing_calls_are_named_without_the_query_string()
    {
        await using var app = await TestApp.StartAsync();
        var result = await FullResultAsync(app, await GetAsync(app, "/outgoing"));
        var call = Spans(result).Single();
        Assert.Equal("http", call.GetProperty("k").GetString());
        Assert.Equal($"GET {app.Address.Authority}/spans/{{id}}", call.GetProperty("n").GetString());
    }

    [Fact]
    public async Task A_path_that_isnt_ascii_doesnt_break_the_response()
    {
        await using var app = await TestApp.StartAsync();
        var response = await GetAsync(app, "/caf%C3%A9%0D%0AX-Injected:1");
        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        Assert.True(response.Headers.Contains("X-Diag-Id"));
        Assert.False(response.Headers.Contains("X-Injected"));
    }

    [Fact]
    public async Task The_header_keeps_to_its_limit()
    {
        await using var app = await TestApp.StartAsync(o => o.MaxHeaderLength = 300);
        var response = await GetAsync(app, "/spans/50");

        Assert.True(Header(response, "X-Diag-Spans").Length <= 300);
        Assert.Contains("outer", Header(response, "X-Diag-Spans"));
        Assert.DoesNotContain("omitted;count=0", Header(response, "X-Diag-Summary"));
        Assert.Equal(51, Spans(await FullResultAsync(app, response)).Count);
    }

    [Fact]
    public async Task Apps_in_one_process_dont_record_each_other()
    {
        await using var first = await TestApp.StartAsync();
        await using var second = await TestApp.StartAsync();
        Assert.Equal(3, Spans(await FullResultAsync(first, await GetAsync(first, "/spans/2"))).Count);
        Assert.Equal(3, Spans(await FullResultAsync(second, await GetAsync(second, "/spans/2"))).Count);
    }

    [Fact]
    public async Task Concurrent_requests_keep_their_own_spans_through_to_the_csv()
    {
        await using var app = await TestApp.StartAsync();
        var folder = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        var session = new DiagnosticsSession(new() { RunId = "build, \"42\"" });
        using var client = session.CreateClient(app.Address);

        await Task.WhenAll(Enumerable.Range(0, 200).Select(async i =>
        {
            using (session.Scenario($"count {i % 5}")) await client.GetStringAsync($"/spans/{i % 5}");
        }));
        await session.SaveAsync(folder);

        var rows = ReadCsv(Path.Combine(folder, "spans.csv"));
        var requests = rows.GroupBy(r => r["request_no"]).ToList();
        Assert.Equal(200, requests.Count);
        foreach (var request in requests)
        {
            Assert.Equal($"count {request.Count(r => r["name"] == "inner")}", request.First()["scenario"]);
            Assert.True(request.All(r => r["data_source"] == "full" && r["run_id"] == "build, \"42\"" && r["route"] == "/spans/{count:int}"));
        }

        var summary = ReadCsv(Path.Combine(folder, "summary.csv"));
        var inner = summary.Single(r => r["scenario"] == "count 4" && r["name"] == "inner");
        Assert.Equal("40", inner["requests"]);
        Assert.Equal("4", inner["calls_per_request"]);
        Directory.Delete(folder, true);
    }

    [Fact]
    public async Task Repeated_queries_are_counted_and_missing_results_are_marked()
    {
        await using var app = await TestApp.StartAsync(o => o.MaxStoredRequests = 1);
        var folder = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        var session = new DiagnosticsSession();
        using var client = session.CreateClient(app.Address);
        await client.GetStringAsync("/queries/2"); // forgotten by the app once the next request arrives
        await client.GetStringAsync("/queries/6");
        await session.SaveAsync(folder);

        var rows = ReadCsv(Path.Combine(folder, "spans.csv"));
        Assert.Equal("header", rows.First(r => r["request_no"] == "1")["data_source"]);
        Assert.Equal("full", rows.First(r => r["request_no"] == "2")["data_source"]);
        var query = ReadCsv(Path.Combine(folder, "summary.csv")).Single(r => r["kind"] == "db");
        Assert.Equal("6", query["max_query_repeats_in_request"]);
        Assert.Equal("1", query["incomplete_requests"]);
        Directory.Delete(folder, true);
    }

    private static List<Dictionary<string, string>> ReadCsv(string path)
    {
        var rows = new List<List<string>>();
        var row = new List<string>();
        var field = new System.Text.StringBuilder();
        var quoted = false;
        var text = File.ReadAllText(path);
        for (var i = 0; i < text.Length; i++)
        {
            var c = text[i];
            if (quoted && c == '"' && i + 1 < text.Length && text[i + 1] == '"') { field.Append('"'); i++; }
            else if (c == '"') quoted = !quoted;
            else if (!quoted && c is ',' or '\n' && !quoted)
            {
                row.Add(field.ToString());
                field.Clear();
                if (c == '\n') { rows.Add(row); row = []; }
            }
            else field.Append(c);
        }
        return [.. rows.Skip(1).Select(r => rows[0].Zip(r).ToDictionary(p => p.First, p => p.Second))];
    }
}
