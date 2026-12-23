using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using ReeveWorkflow.EntityFrameworkCore;

namespace ReeveWorkflow.EntityFrameworkCore.PostgreSql.Tests;

[Collection(PostgresCollection.Name), DropTestDatabases]
[Trait("Category", "Docker")]
public sealed class MigrationRaceTests(PostgresServer server)
{
    private const long SchemaLockKey = 5_245_452_026_090_918;

    [Fact]
    public async Task Two_replicas_migrating_one_empty_database_under_a_boot_lock_both_finish()
    {
        var connectionString = await server.CreateDatabaseAsync("migration_race");
        await using var first = Replica(connectionString);
        await using var second = Replica(connectionString);

        var outcomes = await Task.WhenAll(
            Task.Run(() => MigrateUnderLockAsync(first, connectionString)),
            Task.Run(() => MigrateUnderLockAsync(second, connectionString)));

        outcomes.Should().AllSatisfy(failure => failure.Should().BeNull(
            "Entity Framework's own lock is let go between migrations while each replica works from the list it "
            + "read at the start, so without a boot lock the loser applies a migration the winner has already applied"));
    }

    private static async Task<Exception?> MigrateUnderLockAsync(ServiceProvider replica, string connectionString)
    {
        await using var gate = new NpgsqlConnection(new NpgsqlConnectionStringBuilder(connectionString) { Pooling = false }.ConnectionString);
        await gate.OpenAsync();
        await using var ask = new NpgsqlCommand($"SELECT pg_try_advisory_lock({SchemaLockKey})", gate);
        using var pause = new PeriodicTimer(TimeSpan.FromMilliseconds(50));
        while (!(bool)(await ask.ExecuteScalarAsync())!)
            await pause.WaitForNextTickAsync();

        try
        {
            await using var scope = replica.CreateAsyncScope();
            await scope.ServiceProvider.GetRequiredService<IWorkflowSchemaMigrator>().MigrateAsync(CancellationToken.None);
            return null;
        }
        catch (Exception ex)
        {
            return ex;
        }
    }

    private static ServiceProvider Replica(string connectionString)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddWorkflows(workflows => workflows.ConfigureDbContext(options => options.UseNpgsql(connectionString)))
            .AddPostgreSqlSchema();
        return services.BuildServiceProvider();
    }
}
