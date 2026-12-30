using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql;
using ReeveWorkflow.Core.Model;

namespace ReeveWorkflow.EntityFrameworkCore.PostgreSql.Tests;

[Collection(PostgresCollection.Name), DropTestDatabases]
[Trait("Category", "Docker")]
public sealed class WorkflowExecutionNodeLogPlainTableMigrationTests(PostgresServer server)
{
    private const string Previous = "20261230072622_WorkflowExecutionLogIndexes";

    private const string Upgrade = "20261230082703_WorkflowExecutionNodeLogPlainTable";

    private static readonly DateTimeOffset Start = new(2026, 12, 17, 10, 30, 0, TimeSpan.Zero);

    [Fact]
    public async Task The_upgrade_deletes_recorded_steps_and_keeps_the_runs_which_then_record_and_cascade_new_ones()
    {
        var world = await WorldAsync("plain_step_table_upgrade");
        await using (var db = Context(world.ConnectionString))
            (await db.WorkflowExecutionSteps.Select(step => step.NodeId).ToListAsync()).Should().BeEquivalentTo("before", "also before");

        await MigrateAsync(world.ConnectionString, Upgrade);

        (await HypertablesAsync(world.ConnectionString)).Should().Be("0");
        await using (var db = Context(world.ConnectionString))
        {
            (await db.WorkflowExecutionSteps.CountAsync()).Should().Be(0);
            (await db.WorkflowExecutionLogs.Select(log => log.Id).ToListAsync()).Should().Equal(world.RunId);
            (await db.WorkflowExecutionLogEntries.Select(entry => entry.ExecutionLogId).ToListAsync()).Should().Equal(world.RunId);
        }

        await MigrateAsync(world.ConnectionString, null);
        var newRun = Guid.NewGuid();
        await using (var db = Context(world.ConnectionString))
        {
            db.WorkflowExecutionLogs.Add(Log(world, newRun));
            db.WorkflowExecutionSteps.AddRange(Step(world.RunId, "resumed"), Step(newRun, "first"));
            await db.SaveChangesAsync();
        }

        await using (var db = Context(world.ConnectionString))
        {
            (await db.WorkflowExecutionSteps.Where(step => step.ExecutionLogId == world.RunId).Select(step => step.NodeId).ToListAsync())
                .Should().Equal("resumed");
            await db.WorkflowExecutionLogs.Where(log => log.Id == world.RunId).ExecuteDeleteAsync();
            (await db.WorkflowExecutionSteps.Select(step => step.NodeId).ToListAsync()).Should().Equal("first");
        }
    }

    [Fact]
    public async Task A_writer_that_read_the_run_before_the_upgrade_asked_for_its_lock_commits_a_step_and_the_upgrade_then_completes()
    {
        var world = await WorldAsync("plain_step_table_concurrent");
        var deadline = TimeSpan.FromSeconds(30);
        await using var writer = new NpgsqlConnection(Named(world.ConnectionString, "writer"));
        await writer.OpenAsync();
        await using var held = await writer.BeginTransactionAsync();
        await ExecuteAsync(writer, held, $"SELECT 1 FROM automation.workflow_execution_logs WHERE id = '{world.RunId}'");

        var migration = MigrateAsync(Named(world.ConnectionString, "upgrade"), Upgrade);
        await TestDatabase.EventuallyAsync(
            () => BlockedAsync(world.ConnectionString), blocked => blocked, deadline, "the upgrade to wait for the writer");
        migration.IsFaulted.Should().BeFalse();
        var written = await ExecuteAsync(writer, held, $"""
            INSERT INTO automation.execution_node_log ("Id", "ExecutionLogId", "NodeId", "NodeType", "StartedAt", "EndedAt", "DurationMs", "Status", "SortOrder", "AttemptNumber")
            VALUES (gen_random_uuid(), '{world.RunId}', 'late', 'script', now(), now(), 0, {(int)WorkflowExecutionStepStatus.Succeeded}, 1, 1)
            """);
        await held.CommitAsync().WaitAsync(deadline);
        await migration.WaitAsync(deadline);

        written.Should().Be(1);
        await using var db = Context(world.ConnectionString);
        (await db.Database.GetAppliedMigrationsAsync()).Last().Should().Be(Upgrade);
    }

    [Fact]
    public async Task Going_back_past_the_upgrade_is_refused_and_leaves_the_database_as_it_was()
    {
        var connectionString = await server.CreateDatabaseAsync("plain_step_table_back");
        await MigrateAsync(connectionString, Upgrade);
        var migrated = await MigrationScriptTests.SchemaAsync(connectionString);

        var back = () => MigrateAsync(connectionString, Previous);

        (await back.Should().ThrowAsync<NotSupportedException>())
            .WithMessage("WorkflowExecutionNodeLogPlainTable cannot be reverted: the recorded steps it deleted cannot be brought back*");
        (await MigrationScriptTests.SchemaAsync(connectionString)).Should().Be(migrated);
        await using var db = Context(connectionString);
        (await db.Database.GetAppliedMigrationsAsync()).Last().Should().Be(Upgrade);
    }

    private async Task<World> WorldAsync(string name)
    {
        var connectionString = await server.CreateDatabaseAsync(name);
        await MigrateAsync(connectionString, Previous);
        var workflowId = await TestDatabase.SeedAsync(connectionString, name, """{"nodes":[],"edges":[]}""");

        await using var db = Context(connectionString);
        var versionId = await db.WorkflowVersions.Where(version => version.WorkflowId == workflowId).Select(version => version.Id).SingleAsync();
        var world = new World(connectionString, workflowId, versionId, Guid.NewGuid());
        db.WorkflowExecutionLogs.Add(Log(world, world.RunId));
        db.WorkflowExecutionSteps.AddRange(Step(world.RunId, "before"), Step(world.RunId, "also before", Start.AddDays(30)));
        db.WorkflowExecutionLogEntries.Add(
            new WorkflowExecutionLogEntry(Guid.NewGuid(), world.RunId, "a", "script", LogEntryLevel.Info, "kept", null, null, null, Start));
        await db.SaveChangesAsync();
        return world;
    }

    private static WorkflowExecutionLog Log(World world, Guid runId) =>
        new(runId, null, world.WorkflowId, world.VersionId, null, WorkflowExecutionStatus.Running, Start);

    private static WorkflowExecutionStep Step(Guid runId, string nodeId, DateTimeOffset? startedAt = null) =>
        new(Guid.NewGuid(), runId, nodeId, "script", startedAt ?? Start, startedAt ?? Start, 0,
            WorkflowExecutionStepStatus.Succeeded, 0, null, null, null, null);

    private static WorkflowDbContext Context(string connectionString) =>
        new(new DbContextOptionsBuilder<WorkflowDbContext>().UseNpgsql(connectionString).UseWorkflowPostgreSqlSchema().Options);

    private static async Task MigrateAsync(string connectionString, string? target)
    {
        await using var context = Context(connectionString);
        await context.GetService<IMigrator>().MigrateAsync(target);
    }

    private static string Named(string connectionString, string session) =>
        new NpgsqlConnectionStringBuilder(connectionString) { ApplicationName = session }.ConnectionString;

    private static async Task<int> ExecuteAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, string sql)
    {
        await using var command = new NpgsqlCommand(sql, connection, transaction);
        return await command.ExecuteNonQueryAsync();
    }

    private static Task<bool> BlockedAsync(string connectionString) => ScalarAsync(connectionString, """
        SELECT count(*) > 0
        FROM pg_stat_activity AS waiting
        JOIN pg_stat_activity AS holding ON holding.pid = ANY (pg_blocking_pids(waiting.pid))
        WHERE waiting.datname = current_database() AND waiting.application_name = 'upgrade' AND holding.application_name = 'writer'
        """, value => (bool)value);

    private static Task<string> HypertablesAsync(string connectionString) => ScalarAsync(
        connectionString, "SELECT count(*) FROM timescaledb_information.hypertables WHERE hypertable_schema = 'automation'",
        value => value.ToString()!);

    private static async Task<T> ScalarAsync<T>(string connectionString, string sql, Func<object, T> read)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(sql, connection);
        return read((await command.ExecuteScalarAsync())!);
    }

    private sealed record World(string ConnectionString, Guid WorkflowId, Guid VersionId, Guid RunId);
}
