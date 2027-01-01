using System.Diagnostics;

namespace SampleApi;

/// <summary>
/// Lets the sample run without PostgreSQL by emitting the activity Npgsql would. Don't copy this: in a real app, EF Core
/// and Npgsql do it for you.
/// </summary>
internal static class PretendDatabase
{
    private static readonly ActivitySource Source = new("Npgsql");

    public static async Task QueryAsync(string sql, int milliseconds)
    {
        using var activity = Source.StartActivity("sample", ActivityKind.Client);
        activity?.SetTag("db.system.name", "postgresql").SetTag("db.query.text", sql);
        await Task.Delay(milliseconds);
    }
}
