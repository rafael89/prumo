using Microsoft.EntityFrameworkCore;
using Npgsql;
using Prumo.Infrastructure.Persistence;

namespace Prumo.Domain.Tests;

internal static class PostgresReadTest
{
    public static async Task RunAsync(Func<PrumoDbContext, Task> run, Action<string> onCommand)
    {
        var ct = TestContext.Current.CancellationToken;
        var admin = new NpgsqlConnectionStringBuilder("Host=localhost;Port=5432;Database=postgres;Username=postgres;Password=dev123");
        var database = $"prumo_reads_{Guid.NewGuid():N}";
        await using var connection = new NpgsqlConnection(admin.ConnectionString);
        await connection.OpenAsync(ct);
        await using (var create = new NpgsqlCommand($"CREATE DATABASE \"{database}\"", connection))
            await create.ExecuteNonQueryAsync(ct);
        try
        {
            var options = new DbContextOptionsBuilder<PrumoDbContext>()
                .LogTo(onCommand, [Microsoft.EntityFrameworkCore.Diagnostics.RelationalEventId.CommandExecuted])
                .UseNpgsql(new NpgsqlConnectionStringBuilder(admin.ConnectionString) { Database = database }.ConnectionString,
                    options => options.UseQuerySplittingBehavior(QuerySplittingBehavior.SplitQuery)).Options;
            await using var db = new PrumoDbContext(options);
            await db.Database.MigrateAsync(ct);
            await run(db);
        }
        finally
        {
            await using var drop = new NpgsqlCommand($"DROP DATABASE IF EXISTS \"{database}\" WITH (FORCE)", connection);
            await drop.ExecuteNonQueryAsync(CancellationToken.None);
        }
    }
}
