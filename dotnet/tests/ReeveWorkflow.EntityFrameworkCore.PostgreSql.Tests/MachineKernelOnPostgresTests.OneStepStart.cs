using AwesomeAssertions;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using ReeveWorkflow.Core.Hosting;
using ReeveWorkflow.Core.Model;
using ReeveWorkflow.EntityFrameworkCore;
using ReeveWorkflow.Machine.Kernel;

namespace ReeveWorkflow.EntityFrameworkCore.PostgreSql.Tests;

public sealed partial class MachineKernelOnPostgresTests
{
    private const string BeforeOneStepStart = "20261230100942_WorkflowMachineRunBook";

    private const string PollIntervalColumns = """
        SELECT count(*) FROM information_schema.columns
        WHERE table_schema = 'automation' AND table_name = 'workflows' AND column_name = 'wait_poll_interval_seconds'
        """;

    [Theory]
    [InlineData(WorkflowMode.Single)]
    [InlineData(WorkflowMode.Restart)]
    [InlineData(WorkflowMode.Parallel)]
    [InlineData(WorkflowMode.Queued)]
    public async Task The_upgrade_queues_an_undecided_run_which_takes_the_next_free_place_and_runs_to_its_end(WorkflowMode mode)
    {
        var world = await WorldAsync($"one_step_{mode}".ToLowerInvariant(), mode, waits: false);
        var holder = (await world.StartAsync()).Run.Should().ContainSingle().Subject;
        await MigrateAsync(world, BeforeOneStepStart);
        var undecided = await world.AdmissionWithNoLeafStartedAsync();
        await InsertAdmittedAsync(world, undecided);
        var queuedElsewhere = await InsertQueuedInAnotherWorkflowAsync(world);
        await ExecuteAsync(world.ConnectionString, $"UPDATE automation.workflows SET wait_poll_interval_seconds = 30 WHERE id = '{world.WorkflowId}'");

        await MigrateAsync(world, null);

        (await world.Store.FindAsync(undecided.ExecutionId))!.Row.Should().Match<MachineRunRow>(row => row.State == MachineRunState.Queued && row.Revision == 1);
        (await world.Store.FindAsync(queuedElsewhere))!.Row.State.Should().Be(MachineRunState.Queued);
        (await world.Store.FindAsync(holder.ExecutionId))!.Row.State.Should().Be(MachineRunState.Running);
        (await CountAsync(world, PollIntervalColumns)).Should().Be(0);
        var undecidedAgain = () => ExecuteAsync(world.ConnectionString, $"UPDATE automation.machine_runs SET state = 'Admitted' WHERE execution_id = '{queuedElsewhere}'");
        (await undecidedAgain.Should().ThrowAsync<PostgresException>()).Which.ConstraintName.Should().Be("ck_machine_runs_state");

        var held = await world.Workflow.TickAsync(CancellationToken.None);
        (await world.Store.CommitAsync(new MachineRunCommit(
            holder.ExecutionId, holder.Revision, undecided.Image, new MachineRunTarget.Finished(MachineRunOutcome.Completed), null, Start)))
            .Should().BeOfType<MachineRunCommitResult.Committed>();
        var freed = await world.Workflow.TickAsync(CancellationToken.None);
        using var kernel = world.NewKernel(undecided.ExecutionId);
        await kernel.ActivateAsync(CancellationToken.None);
        var last = await SettleAsync(kernel);

        held.Run.Select(row => row.ExecutionId).Should().Equal(holder.ExecutionId);
        held.Cancel.Should().BeEmpty();
        freed.Failures.Should().BeEmpty();
        freed.Run.Select(row => row.ExecutionId).Should().Equal(undecided.ExecutionId);
        freed.Audit.Should().ContainSingle().Which.Should().BeOfType<MachineWorkflowAudit.Granted>().Which.From.Should().Be(MachineRunState.Queued);
        last.Should().BeOfType<MachineRunStep.Ended>().Which.Row.Outcome.Should().Be(MachineRunOutcome.Completed);
        (await world.LogAsync(undecided.ExecutionId)).Status.Should().Be(WorkflowExecutionStatus.Succeeded);
    }

    [Fact]
    public async Task Going_back_from_the_upgrade_restores_the_poll_interval_column_and_allows_an_undecided_run_again()
    {
        var world = await WorldAsync("one_step_down", WorkflowMode.Queued, waits: false);

        await MigrateAsync(world, BeforeOneStepStart);

        (await CountAsync(world, PollIntervalColumns)).Should().Be(1);
        var undecided = await world.AdmissionWithNoLeafStartedAsync();
        await InsertAdmittedAsync(world, undecided);
        (await CountAsync(world, "SELECT count(*) FROM automation.machine_runs WHERE state = 'Admitted'")).Should().Be(1);
    }

    private static async Task MigrateAsync(KernelWorld world, string? target)
    {
        await using var scope = world.Services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<WorkflowDbContext>().GetService<IMigrator>().MigrateAsync(target);
    }

    private static async Task InsertAdmittedAsync(KernelWorld world, MachineRunAdmission admission)
    {
        await using var connection = new NpgsqlConnection(world.ConnectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand("""
            INSERT INTO automation.machine_runs
                (execution_id, workflow_id, state, revision, wait_sequence, image, history_cursor, owner_user_id, start_kind,
                 trace_mode, record_log_entries, admitted_at, updated_at, root_version_id, pinned_workflow_ids, pinned_version_ids)
            VALUES ($1, $2, 'Admitted', 1, 0, $3, $4, $5, $6, $7, $8, $9, $9, $10, $11, $12)
            """, connection)
        {
            Parameters =
            {
                new() { Value = admission.ExecutionId },
                new() { Value = admission.WorkflowId },
                new() { Value = admission.Image },
                new() { Value = admission.HistoryCursorJson },
                new() { Value = admission.OwnerUserId },
                new() { Value = (int)admission.StartKind },
                new() { Value = (int)admission.TraceMode },
                new() { Value = admission.RecordLogEntries },
                new() { Value = admission.AdmittedAt },
                new() { Value = admission.PinnedVersions.Single(pin => pin.WorkflowId == admission.WorkflowId).VersionId },
                new() { Value = admission.PinnedVersions.Select(pin => pin.WorkflowId).ToArray() },
                new() { Value = admission.PinnedVersions.Select(pin => pin.VersionId).ToArray() },
            },
        };
        await command.ExecuteNonQueryAsync();
    }

    private static async Task<Guid> InsertQueuedInAnotherWorkflowAsync(KernelWorld world)
    {
        var workflowId = Guid.NewGuid();
        var executionId = Guid.NewGuid();
        await ExecuteAsync(world.ConnectionString, $"""
            INSERT INTO automation.workflows (id, name, created_by_user_id, created_at_utc, updated_at_utc)
            VALUES ('{workflowId}', 'other', gen_random_uuid(), now(), now());
            INSERT INTO automation.machine_runs
                (execution_id, workflow_id, state, revision, wait_sequence, image, history_cursor, owner_user_id, start_kind, trace_mode, record_log_entries, admitted_at, updated_at)
            VALUES ('{executionId}', '{workflowId}', 'Queued', 1, 0, '\x01', '', gen_random_uuid(), 0, 0, true, now(), now())
            """);
        return executionId;
    }

    private static async Task<long> CountAsync(KernelWorld world, string sql)
    {
        await using var connection = new NpgsqlConnection(world.ConnectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(sql, connection);
        return (long)(await command.ExecuteScalarAsync())!;
    }
}
