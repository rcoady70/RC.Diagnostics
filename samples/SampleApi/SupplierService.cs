using RC.Diagnostics;

namespace SampleApi;

public sealed class SupplierService(IHttpClientFactory clients, IConfiguration configuration)
{
    /// <summary>Deliberately slow: it runs one query per supplier.</summary>
    public async Task<List<string>> ListAsync()
    {
        using var span = Diag.Span(); // named SupplierService.ListAsync

        var ids = Enumerable.Range(1, 12).ToList();
        await PretendDatabase.QueryAsync("""SELECT s."Id" FROM "Suppliers" AS s""", 4);

        var names = new List<string>();
        foreach (var id in ids)
        {
            await PretendDatabase.QueryAsync(
                "-- SupplierService.ListAsync names\n\n" + """SELECT n."Name" FROM "SupplierNames" AS n WHERE n."SupplierId" = @id""", 2);
            names.Add($"Supplier {id}");
        }
        span.Tag("suppliers", names.Count);
        return names;
    }

    public async Task<object> GetAsync(int id)
    {
        using var span = Diag.Span();

        await PretendDatabase.QueryAsync("""SELECT s."Id", s."Name" FROM "Suppliers" AS s WHERE s."Id" = @id""", 5);
        var rating = await clients.CreateClient().GetStringAsync($"{configuration["Urls"]}/ratings/{id}");
        var score = Score(id);
        return new { id, rating, score };
    }

    private static int Score(int id)
    {
        using var span = Diag.Span("score supplier");
        Thread.Sleep(8); // stands in for CPU work
        return id * 7 % 100;
    }
}
