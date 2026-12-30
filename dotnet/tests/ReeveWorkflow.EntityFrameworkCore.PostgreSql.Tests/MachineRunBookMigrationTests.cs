using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.DependencyInjection;
using ReeveWorkflow.Core.Hosting;

namespace ReeveWorkflow.EntityFrameworkCore.PostgreSql.Tests;

[Collection(PostgresCollection.Name), DropTestDatabases]
[Trait("Category", "Docker")]
public sealed class MachineRunBookMigrationTests(PostgresServer server)
{
    private const string Previous = "20261230084913_WorkflowMachineRunImageScrub";

    [Fact]
    public async Task The_upgrade_moves_the_pins_of_unfinished_runs_into_their_rows_and_going_back_moves_them_out()
    {
        var connectionString = await server.CreateDatabaseAsync("book_migration");
        await MigrateAsync(connectionString, Previous);
        var workflowId = Guid.NewGuid();
        var callee = Guid.NewGuid();
        var walking = Guid.NewGuid();
        var finished = Guid.NewGuid();
        var pins = new[] { new MachineRunPinned(walking, workflowId, Guid.NewGuid()), new MachineRunPinned(walking, callee, Guid.NewGuid()) };
        await TestDatabase.ExecuteSqlAsync(connectionString, $"""
            INSERT INTO automation.workflows (id, name, created_by_user_id, created_at_utc, updated_at_utc)
            VALUES ('{workflowId}', 'pinned', gen_random_uuid(), now(), now());
            INSERT INTO automation.machine_runs
                (execution_id, workflow_id, state, outcome, revision, wait_sequence, image, history_cursor, owner_user_id, start_kind, trace_mode, record_log_entries, admitted_at, updated_at)
            VALUES
                ('{walking}', '{workflowId}', 'Running', NULL, 1, 0, '\x01', '', gen_random_uuid(), 0, 0, true, now(), now()),
                ('{finished}', '{workflowId}', 'Finished', 'Completed', 2, 0, '\x01', '', gen_random_uuid(), 0, 0, true, now(), now());
            INSERT INTO automation.machine_run_budgets (workflow_id) VALUES ('{workflowId}');
            INSERT INTO automation.machine_run_pins (execution_id, workflow_id, version_id)
            VALUES {string.Join(", ", pins.Select(pin => $"('{pin.ExecutionId}', '{pin.WorkflowId}', '{pin.VersionId}')"))};
            """);

        await MigrateAsync(connectionString, null);

        (await PinnedAsync(connectionString, workflowId, callee)).Should().BeEquivalentTo(pins);

        await MigrateAsync(connectionString, Previous);
        await MigrateAsync(connectionString, null);

        (await PinnedAsync(connectionString, workflowId, callee)).Should().BeEquivalentTo(pins);
    }

    private static async Task<IReadOnlyList<MachineRunPinned>> PinnedAsync(string connectionString, params Guid[] workflowIds)
    {
        await using var container = TestDatabase.Container(connectionString);
        return await new EfMachineRunStore(container.GetRequiredService<IServiceScopeFactory>()).FindPinnedAsync(null, workflowIds);
    }

    private static async Task MigrateAsync(string connectionString, string? target)
    {
        await using var context = new WorkflowDbContext(new DbContextOptionsBuilder<WorkflowDbContext>()
            .UseNpgsql(connectionString).UseWorkflowPostgreSqlSchema().Options);
        await context.GetService<IMigrator>().MigrateAsync(target);
    }
}
