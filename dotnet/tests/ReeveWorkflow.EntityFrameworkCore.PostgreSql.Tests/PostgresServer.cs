using System.Collections.Concurrent;
using System.Reflection;
using Npgsql;
using Testcontainers.PostgreSql;
using Xunit.v3;

namespace ReeveWorkflow.EntityFrameworkCore.PostgreSql.Tests;

public sealed class PostgresServer : IAsyncLifetime
{
    private readonly PostgreSqlContainer postgres =
        new PostgreSqlBuilder("timescale/timescaledb:latest-pg18").WithTmpfsMount("/var/lib/postgresql").Build();

    private static readonly ConcurrentQueue<string> Created = new();

    private static string? adminConnectionString;

    public static void DropCreatedDatabases()
    {
        if (adminConnectionString is null || Created.IsEmpty)
            return;

        NpgsqlConnection.ClearAllPools();
        using var connection = new NpgsqlConnection(adminConnectionString);
        connection.Open();
        while (Created.TryDequeue(out var name))
        {
            using var drop = new NpgsqlCommand($"DROP DATABASE IF EXISTS \"{name}\" WITH (FORCE)", connection);
            drop.ExecuteNonQuery();
        }
    }

    public async Task<string> CreateDatabaseAsync(string name, bool dropAfterTest = true)
    {
        await using (var connection = new NpgsqlConnection(postgres.GetConnectionString()))
        {
            await connection.OpenAsync();
            await using var create = new NpgsqlCommand($"CREATE DATABASE \"{name}\"", connection);
            await create.ExecuteNonQueryAsync();
        }

        if (dropAfterTest)
            Created.Enqueue(name);

        return new NpgsqlConnectionStringBuilder(postgres.GetConnectionString())
        {
            Database = name,
            MaxPoolSize = 20,
            ConnectionIdleLifetime = 30
        }.ConnectionString;
    }

    public async ValueTask InitializeAsync()
    {
        await postgres.StartAsync();
        adminConnectionString = postgres.GetConnectionString();
    }

    public async ValueTask DisposeAsync()
    {
        adminConnectionString = null;
        await postgres.DisposeAsync();
    }
}

[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class PostgresCollection : ICollectionFixture<PostgresServer>
{
    public const string Name = "postgres";
}

[AttributeUsage(AttributeTargets.Class)]
public sealed class DropTestDatabasesAttribute : BeforeAfterTestAttribute
{
    public override void After(MethodInfo methodUnderTest, IXunitTest test) => PostgresServer.DropCreatedDatabases();
}
