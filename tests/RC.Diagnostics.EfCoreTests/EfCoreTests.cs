using RC.Diagnostics.Testing;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace RC.Diagnostics.EfCoreTests;

/// <summary>
/// Checks capture against real EF Core and PostgreSQL. Set DIAG_TEST_POSTGRES to a connection string to run it.
/// It only reads the built-in pg_tables view.
/// </summary>
public sealed class EfCoreTests
{
    [Fact]
    public async Task Ef_core_queries_are_recorded()
    {
        var connectionString = Environment.GetEnvironmentVariable("DIAG_TEST_POSTGRES");
        Assert.False(string.IsNullOrEmpty(connectionString), "Set DIAG_TEST_POSTGRES to a PostgreSQL connection string.");

        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = "Development" });
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Services.AddDbContext<CatalogContext>(options => options.UseNpgsql(connectionString));
        builder.Services.AddDiagnostics(options => { options.Enabled = true; options.EnableEndpoint = true; });
        await using var app = builder.Build();
        app.UseDiagnostics();
        app.MapGet("/tables", async (CatalogContext db) =>
        {
            using var span = Diag.Span("list tables");
            return await db.Tables.TagWith("catalog tables").Where(t => t.Schema == "pg_catalog").CountAsync();
        });
        await app.StartAsync();

        var folder = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        var session = new DiagnosticsSession();
        using var client = session.CreateClient(new Uri(app.Urls.First()));
        await client.GetStringAsync("/tables");
        var files = await session.SaveAsync(folder);

        var spans = await File.ReadAllTextAsync(files.Spans);
        Assert.Contains(",db,SELECT pg_catalog.pg_tables,", spans);
        Assert.Contains("query_tag=catalog tables", spans);
        Directory.Delete(folder, true);
    }

    private sealed class CatalogContext(DbContextOptions<CatalogContext> options) : DbContext(options)
    {
        public DbSet<Table> Tables => Set<Table>();

        protected override void OnModelCreating(ModelBuilder model) => model.Entity<Table>(table =>
        {
            table.HasNoKey().ToView("pg_tables", "pg_catalog");
            table.Property(t => t.Schema).HasColumnName("schemaname");
            table.Property(t => t.Name).HasColumnName("tablename");
        });
    }

    private sealed class Table
    {
        public string Schema { get; set; } = "";
        public string Name { get; set; } = "";
    }
}
