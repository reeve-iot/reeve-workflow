using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using ReeveWorkflow.Core.Model;

namespace ReeveWorkflow.EntityFrameworkCore.PostgreSql.Tests;

internal static class TestDatabase
{
    public static readonly Guid Owner = Guid.Parse("11111111-1111-1111-1111-111111111111");

    public static async Task ExecuteSqlAsync(string connectionString, string sql)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(sql, connection) { CommandTimeout = 300 };
        await command.ExecuteNonQueryAsync();
    }

    public static ServiceProvider Container(string connectionString) =>
        new ServiceCollection()
            .AddDbContext<WorkflowDbContext>(db => db.UseNpgsql(connectionString))
            .BuildServiceProvider();

    public static async Task MigrateAsync(string connectionString)
    {
        await using var db = Open(connectionString);
        await db.Database.MigrateAsync();
    }

    public static async Task<Guid> SeedAsync(
        string connectionString, string name, string definitionJson, string? outputParametersJson = null)
    {
        var now = DateTimeOffset.UtcNow;
        await using var db = Open(connectionString);
        var workflow = new Workflow(Guid.NewGuid(), name, description: null, createdByUserId: Owner, createdAtUtc: now);
        db.Workflows.Add(workflow);
        await db.SaveChangesAsync();
        var version = new WorkflowVersion(
            Guid.NewGuid(), workflow.Id, versionNumber: 1, definitionJson, inputParametersJson: null, outputParametersJson: outputParametersJson,
            createdByUserId: Owner, createdAtUtc: now, changeMessage: null, isPublished: true, publishedAtUtc: now);
        db.WorkflowVersions.Add(version);
        await db.SaveChangesAsync();
        workflow.SetCurrentVersion(version, now);
        await db.SaveChangesAsync();
        return workflow.Id;
    }

    public static async Task<T> EventuallyAsync<T>(Func<Task<T>> read, Func<T, bool> condition, TimeSpan within, string expectation)
    {
        using var deadline = new CancellationTokenSource(within);
        using var pause = new PeriodicTimer(TimeSpan.FromMilliseconds(100));
        var last = await read();
        while (!condition(last))
        {
            try
            {
                await pause.WaitForNextTickAsync(deadline.Token);
            }
            catch (OperationCanceledException)
            {
                throw new TimeoutException($"Waited {within.TotalSeconds:0.#}s for {expectation}; last saw {last}.");
            }

            last = await read();
        }

        return last;
    }

    private static WorkflowDbContext Open(string connectionString) =>
        new(new DbContextOptionsBuilder<WorkflowDbContext>().UseNpgsql(connectionString).UseWorkflowPostgreSqlSchema().Options);
}
