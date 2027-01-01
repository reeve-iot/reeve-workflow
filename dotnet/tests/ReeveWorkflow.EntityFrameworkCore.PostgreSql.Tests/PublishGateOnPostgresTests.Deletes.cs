using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using ReeveWorkflow.Core.Execution;
using ReeveWorkflow.Core.Hosting;
using ReeveWorkflow.Core.Model;
using ReeveWorkflow.Editor;
using ReeveWorkflow.EntityFrameworkCore;

namespace ReeveWorkflow.EntityFrameworkCore.PostgreSql.Tests;

public sealed partial class PublishGateOnPostgresTests
{
    [Fact]
    public async Task A_delete_waits_for_an_admission_in_flight_and_then_counts_its_run()
    {
        await using var desk = await DeskAsync("gate_delete_after_admission");
        var created = await desk.CreateAsync(Valid);
        var executionId = Guid.NewGuid();
        await using var admission = await desk.HoldAsync(
            """
            INSERT INTO automation.machine_runs
                (execution_id, workflow_id, state, revision, wait_sequence, image, history_cursor,
                 owner_user_id, start_kind, trace_mode, record_log_entries, admitted_at, updated_at)
            VALUES (@run, @workflow, 'Queued', 1, 0, '\x01', '{}', @owner, 0, 0, false, now(), now())
            """,
            "SELECT 1",
            ("run", executionId), ("workflow", created.Workflow.Id), ("owner", Owner));

        var delete = desk.EditAsync(e => e.DeleteAsync(Owner, created.Workflow.Id));
        (await desk.WaitsInAsync("SELECT 1 FROM \"automation\".\"workflows\"")).Should().BeTrue();
        await admission.CommitAsync();

        (await delete.Awaiting(d => d).Should().ThrowAsync<WorkflowHasActiveExecutionsException>())
            .Which.ActiveExecutionCount.Should().Be(1);
        var store = new EfMachineRunStore(desk.Services.GetRequiredService<IServiceScopeFactory>());
        (await store.FindAsync(executionId)).Should().NotBeNull();
        (await desk.ReadAsync(c => c.Workflows.AnyAsync(w => w.Id == created.Workflow.Id))).Should().BeTrue();
    }

    [Fact]
    public async Task A_second_delete_waits_for_the_first_and_is_told_the_workflow_is_not_there()
    {
        await using var desk = await DeskAsync("gate_delete_twice");
        var created = await desk.CreateAsync(Valid);
        Task? second = null;
        var waited = false;
        desk.Hooks.BeforeCommand(
            sql => sql.Contains("count(*)", StringComparison.Ordinal) && sql.Contains("machine_runs", StringComparison.Ordinal),
            async () =>
            {
                second = Task.Run(() => desk.EditAsync(e => e.DeleteAsync(Owner, created.Workflow.Id)));
                waited = await desk.WaitsInAsync("SELECT 1 FROM \"automation\".\"workflows\"");
            });

        await desk.EditAsync(e => e.DeleteAsync(Owner, created.Workflow.Id));

        desk.Hooks.Fired.Should().Be(1);
        waited.Should().BeTrue();
        await second!.Awaiting(s => s).Should().ThrowAsync<WorkflowNotFoundException>();
    }

    [Fact]
    public async Task An_admission_that_meets_a_delete_in_flight_waits_for_it_and_is_refused_as_a_missing_workflow()
    {
        await using var desk = await DeskAsync("gate_admission_after_delete");
        var created = await desk.CreateAsync(Valid);
        var store = new EfMachineRunStore(desk.Services.GetRequiredService<IServiceScopeFactory>());
        var executionId = Guid.NewGuid();
        Task? admission = null;
        var waited = false;
        desk.Hooks.BeforeCommand(
            sql => sql.Contains("count(*)", StringComparison.Ordinal) && sql.Contains("machine_runs", StringComparison.Ordinal),
            async () =>
            {
                admission = Task.Run(() => store.StartAsync(new MachineRunAdmission(
                    executionId, created.Workflow.Id, [1], "{}", Owner, null, WorkflowStartKind.Manual, WorkflowTraceMode.Full, true,
                    DateTimeOffset.UtcNow, [new MachineRunPin(created.Workflow.Id, created.VersionId!.Value)]),
                    DateTimeOffset.UtcNow, _ => throw new InvalidOperationException("The start of a deleted workflow opens no history.")));
                waited = await desk.WaitsInAsync("INSERT INTO \"automation\".\"machine_run_budgets\"");
            });

        await desk.EditAsync(e => e.DeleteAsync(Owner, created.Workflow.Id));

        desk.Hooks.Fired.Should().Be(1);
        waited.Should().BeTrue();
        (await admission!.Awaiting(a => a).Should().ThrowAsync<MachineRunStoreException>())
            .Which.Code.Should().Be(MachineRunStoreRules.WorkflowMissing);
        (await store.FindAsync(executionId)).Should().BeNull();
    }
}
