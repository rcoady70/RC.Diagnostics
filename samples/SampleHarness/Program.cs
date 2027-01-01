using RC.Diagnostics.Testing;

// Start SampleApi first, then: dotnet run --project samples/SampleHarness
var baseAddress = new Uri(args.Length > 0 ? args[0] : "http://localhost:5080");

var session = new DiagnosticsSession();
using var client = session.CreateClient(baseAddress);

using (session.Scenario("warm-up"))
{
    await client.GetStringAsync("/suppliers");
    await client.GetStringAsync("/suppliers/1");
}

using (session.Scenario("one at a time"))
{
    for (var i = 1; i <= 20; i++)
    {
        await client.GetStringAsync("/suppliers");
        await client.GetStringAsync($"/suppliers/{i}");
    }
}

using (session.Scenario("20 at once"))
{
    await Task.WhenAll(Enumerable.Range(1, 100).Chunk(5).Select(async ids =>
    {
        foreach (var id in ids) await client.GetStringAsync($"/suppliers/{id}");
    }));
}

var files = await session.SaveAsync("diagnostics-results");
Console.WriteLine($"Saved:\n  {files.Summary}\n  {files.Spans}\n  {files.About}");
