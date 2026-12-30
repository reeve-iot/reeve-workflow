using System.Data.Common;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore.Diagnostics;
using ReeveWorkflow.Core.Hosting;
using ReeveWorkflow.Core.Model;
using ReeveWorkflow.EntityFrameworkCore;

namespace ReeveWorkflow.EntityFrameworkCore.PostgreSql.Tests;

public sealed partial class MachineRunStoreOnPostgresTests
{
    [Fact]
    public async Task A_start_that_gets_a_place_is_stored_running_with_its_pins_and_an_open_history()
    {
        var world = await WorldAsync("start_granted", WorkflowMode.Single, budgetRow: false);
        var admission = Admission(world);

        var granted = (await StartAsync(world, admission)).Should().BeOfType<MachineRunDecision.Granted>().Subject;

        granted.Row.Should().Match<MachineRunRow>(row => row.State == MachineRunState.Running && row.GrantedAt == Now && row.AdmittedAt == Now && row.AdmissionOrder > 0);
        var stored = (await world.Store.FindAsync(admission.ExecutionId))!;
        stored.Row.Should().Be(granted.Row);
        stored.Image.Should().Equal(admission.Image);
        stored.HistoryCursorJson.Should().Be("opened");
        (await world.Store.FindPinnedAsync(null, [world.WorkflowId])).Should().Equal(
            new MachineRunPinned(admission.ExecutionId, world.WorkflowId, admission.PinnedVersions.Single().VersionId));
        (await world.CountAsync($"SELECT count(*) FROM automation.workflow_execution_logs WHERE id = '{admission.ExecutionId}' AND status = {(int)WorkflowExecutionStatus.Running}")).Should().Be(1);
        world.Metrics.ImageSizes.Should().Equal(admission.Image.Length);
        (await CommitAsync(world, admission.ExecutionId, granted.Row.Revision, Completed)).PlaceReleased.Should().BeTrue();
    }

    [Fact]
    public async Task Concurrent_starts_in_single_mode_leave_one_run_and_store_nothing_of_the_others()
    {
        var world = await WorldAsync("start_single_race", WorkflowMode.Single);

        var decisions = await StartBlockedTogetherAsync(world, 8);

        var granted = decisions.OfType<MachineRunDecision.Granted>().Should().ContainSingle().Subject;
        decisions.OfType<MachineRunDecision.Refused>().Should().HaveCount(7).And.OnlyContain(
            refused => refused.Refusal == MachineRunRefusal.Skipped && refused.Reason == "single_mode_already_running");
        (await world.Store.ListUnfinishedAsync(null)).Should().Equal(granted.Row);
        (await world.CountAsync("SELECT count(*) FROM automation.machine_run_pins")).Should().Be(1);
        (await world.CountAsync("SELECT count(*) FROM automation.workflow_execution_logs")).Should().Be(1);
        world.Metrics.ImageSizes.Should().ContainSingle();
    }

    [Fact]
    public async Task Concurrent_starts_in_queued_mode_fill_the_places_and_the_queue_and_the_rest_is_refused()
    {
        var world = await WorldAsync("start_queued_race", WorkflowMode.Queued, concurrent: 2, queued: 3);

        var decisions = await StartBlockedTogetherAsync(world, 8);

        decisions.OfType<MachineRunDecision.Granted>().Should().HaveCount(2);
        decisions.OfType<MachineRunDecision.Queued>().Should().HaveCount(3).And.OnlyContain(queued => queued.Row.State == MachineRunState.Queued && queued.Row.GrantedAt == null);
        decisions.OfType<MachineRunDecision.Refused>().Should().HaveCount(3).And.OnlyContain(refused => refused.Reason == "queue_full");
        (await world.Store.ListUnfinishedAsync(null)).Should().HaveCount(5);
        (await world.CountAsync("SELECT count(*) FROM automation.workflow_execution_logs")).Should().Be(2);
    }

    [Fact]
    public async Task A_start_in_restart_mode_supersedes_the_holder_and_takes_the_turn_of_the_start_that_waited()
    {
        var world = await WorldAsync("start_restart", WorkflowMode.Restart);
        var holder = (await StartAsync(world, Admission(world))).Should().BeOfType<MachineRunDecision.Granted>().Subject.Row;
        var waited = (await StartAsync(world, Admission(world))).Should().BeOfType<MachineRunDecision.RestartPending>().Subject.Row;

        var newest = (await StartAsync(world, Admission(world))).Should().BeOfType<MachineRunDecision.RestartPending>().Subject;

        newest.Superseding.Should().Equal(holder.ExecutionId);
        newest.StoodAside.Should().Equal(waited);
        (await world.Store.ListUnfinishedAsync(null)).Should().Equal(holder, newest.Row);
        await CommitAsync(world, holder.ExecutionId, holder.Revision, Completed);
        (await world.Store.PromoteAsync(world.WorkflowId, Now, world.Opening)).Granted.Should().ContainSingle().Which.Row.ExecutionId.Should().Be(newest.Row.ExecutionId);
    }

    [Fact]
    public async Task A_start_of_a_run_that_is_stored_or_of_a_workflow_that_is_not_is_refused_by_name_and_writes_nothing()
    {
        var world = await WorldAsync("start_refused", WorkflowMode.Parallel, concurrent: 3);
        var admission = Admission(world);
        var first = (await StartAsync(world, admission)).Should().BeOfType<MachineRunDecision.Granted>().Subject;

        var again = () => StartAsync(world, admission with { Image = [9] });
        var noWorkflow = () => StartAsync(world, Admission(world) with { WorkflowId = Guid.NewGuid() });
        var noPins = () => StartAsync(world, Admission(world) with { PinnedVersions = [] });

        (await again.Should().ThrowAsync<MachineRunStoreException>()).Which.Code.Should().Be(MachineRunStoreRules.RunExists);
        (await noWorkflow.Should().ThrowAsync<MachineRunStoreException>()).Which.Code.Should().Be(MachineRunStoreRules.WorkflowMissing);
        (await noPins.Should().ThrowAsync<MachineRunStoreException>()).Which.Code.Should().Be(MachineRunStoreRules.PinsInvalid);
        (await world.Store.ListUnfinishedAsync(null)).Should().Equal(first.Row);
        (await world.Store.FindAsync(admission.ExecutionId))!.Image.Should().Equal(admission.Image);
        (await world.CountAsync("SELECT count(*) FROM automation.machine_run_budgets")).Should().Be(1);
    }

    [Fact]
    public async Task An_opening_that_throws_leaves_nothing_of_the_start()
    {
        var world = await WorldAsync("start_opening_throws", WorkflowMode.Single);
        var admission = Admission(world);

        var start = () => world.Store.StartAsync(admission, Now, _ => throw new InvalidOperationException("opening failed"));

        (await start.Should().ThrowAsync<InvalidOperationException>()).Which.Message.Should().Be("opening failed");
        (await world.Store.FindAsync(admission.ExecutionId)).Should().BeNull();
        (await StartAsync(world, admission)).Should().BeOfType<MachineRunDecision.Granted>();
    }

    [Fact]
    public async Task A_second_start_of_a_stored_run_is_refused_by_name_also_when_the_places_are_taken()
    {
        var world = await WorldAsync("start_twice_full", WorkflowMode.Single);
        var parked = await ParkedOnTriggerAsync(world, "k");
        var holder = (await StartAsync(world, Admission(world))).Should().BeOfType<MachineRunDecision.Granted>().Subject.Row;

        var again = () => StartAsync(world, Admission(world) with { ExecutionId = parked.ExecutionId });

        (await again.Should().ThrowAsync<MachineRunStoreException>()).Which.Code.Should().Be(MachineRunStoreRules.RunExists);
        (await world.Store.ListUnfinishedAsync(null)).Should().Equal(parked, holder);
    }

    [Fact]
    public async Task The_rows_a_start_and_a_commit_answer_carry_the_instants_as_the_database_keeps_them()
    {
        var world = await WorldAsync("start_instants", WorkflowMode.Single);
        var instant = Now.AddTicks(12_345_678).ToOffset(TimeSpan.FromHours(2));
        var admission = Admission(world) with { AdmittedAt = instant };

        var granted = (await world.Store.StartAsync(admission, instant, world.Opening)).Should().BeOfType<MachineRunDecision.Granted>().Subject.Row;
        var stored = (await world.Store.FindAsync(admission.ExecutionId))!.Row;
        var finished = (await world.Store.CommitAsync(new MachineRunCommit(granted, [2], Completed, null, instant.AddTicks(1_111)))).Should().BeOfType<MachineRunCommitResult.Committed>().Subject.Row;

        granted.Should().Be(stored);
        finished.Should().Be((await world.Store.FindAsync(admission.ExecutionId))!.Row);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_start_that_meets_the_deletion_of_its_workflow_waits_for_it_and_finds_the_workflow_missing(bool budgetRow)
    {
        var world = await WorldAsync($"start_delete_{budgetRow}".ToLowerInvariant(), WorkflowMode.Single, budgetRow: budgetRow);
        await using var deletion = await HeldLock.TakeAsync(world.ConnectionString, $"DELETE FROM automation.workflows WHERE id = '{world.WorkflowId}'");

        var start = Task.Run(() => StartAsync(world, Admission(world)));
        await WaitUntilBlockedAsync(world.ConnectionString, 1);
        await deletion.ReleaseAsync();

        var refused = () => start;
        (await refused.Should().ThrowAsync<MachineRunStoreException>()).Which.Code.Should().Be(MachineRunStoreRules.WorkflowMissing);
        (await world.Store.ListUnfinishedAsync(null)).Should().BeEmpty();
    }

    [Fact]
    public async Task A_start_whose_commit_loses_its_answer_says_the_outcome_is_unknown_and_the_run_can_be_looked_up()
    {
        var lost = new LostCommitAnswer();
        var world = await WorldAsync("start_unconfirmed", WorkflowMode.Single, interceptor: lost);
        var admission = Admission(world);
        lost.Armed = true;

        var start = () => StartAsync(world, admission);

        var unconfirmed = (await start.Should().ThrowAsync<MachineRunStoreException>()).Which;
        unconfirmed.Code.Should().Be(MachineRunStoreRules.StartUnconfirmed);
        unconfirmed.InnerException.Should().BeOfType<IOException>();
        (await world.Store.FindAsync(admission.ExecutionId))!.Row.State.Should().Be(MachineRunState.Running);
    }

    [Fact]
    public async Task A_commit_from_a_row_the_writer_holds_moves_the_run_and_a_stale_row_gets_the_stored_one_back()
    {
        var world = await WorldAsync("commit_current", WorkflowMode.Parallel, concurrent: 3);
        var row = (await StartAsync(world, Admission(world))).Should().BeOfType<MachineRunDecision.Granted>().Subject.Row;

        var parked = (await world.Store.CommitAsync(new MachineRunCommit(row, [2], new MachineRunTarget.Parked(MachineRunParkedKind.Trigger, ["k"]), null, Now.AddSeconds(1))))
            .Should().BeOfType<MachineRunCommitResult.Committed>().Subject;
        var stale = await world.Store.CommitAsync(new MachineRunCommit(row, [3], Completed, null, Now));
        var gone = await world.Store.CommitAsync(new MachineRunCommit(row with { ExecutionId = Guid.NewGuid() }, [3], Completed, null, Now));

        parked.PlaceReleased.Should().BeTrue();
        stale.Should().BeOfType<MachineRunCommitResult.Conflict>().Which.Current.Should().Be(parked.Row);
        gone.Should().BeOfType<MachineRunCommitResult.Missing>();
        var stored = (await world.Store.FindAsync(row.ExecutionId))!;
        stored.Row.Should().Be(parked.Row);
        stored.Image.Should().Equal(2);
    }

    [Fact]
    public async Task A_wake_from_a_stale_row_gets_a_conflict_even_when_the_place_is_taken()
    {
        var world = await WorldAsync("commit_stale_wake", WorkflowMode.Single);
        var parked = await ParkedOnTriggerAsync(world, "k");
        var again = (await CommitAsync(world, parked.ExecutionId, parked.Revision, new MachineRunTarget.Parked(MachineRunParkedKind.Trigger, ["k"]))).Row;
        (await StartAsync(world, Admission(world))).Should().BeOfType<MachineRunDecision.Granted>();

        var stale = await world.Store.CommitAsync(new MachineRunCommit(parked, [3], Walking, null, Now));
        var current = await world.Store.CommitAsync(new MachineRunCommit(again, [3], Walking, null, Now));

        stale.Should().BeOfType<MachineRunCommitResult.Conflict>().Which.Current.Should().Be(again);
        current.Should().BeOfType<MachineRunCommitResult.PlaceTaken>().Which.Current.Should().Be(again);
    }

    [Theory]
    [InlineData(WorkflowMode.Parallel)]
    [InlineData(WorkflowMode.Queued)]
    public async Task A_wake_in_parallel_or_queued_mode_takes_a_place_over_the_limit(WorkflowMode mode)
    {
        var world = await WorldAsync($"commit_wake_over_{mode}".ToLowerInvariant(), mode);
        var parked = await ParkedOnTriggerAsync(world, "k");
        (await StartAsync(world, Admission(world))).Should().BeOfType<MachineRunDecision.Granted>();

        var woken = await world.Store.CommitAsync(new MachineRunCommit(parked, [3], Walking, null, Now));

        woken.Should().BeOfType<MachineRunCommitResult.Committed>();
        (await world.Store.ListUnfinishedAsync(world.WorkflowId)).Should().HaveCount(2).And.OnlyContain(row => row.State == MachineRunState.Running);
    }

    [Fact]
    public async Task A_commit_whose_history_row_something_else_ended_is_refused_by_name_and_leaves_the_run()
    {
        var world = await WorldAsync("commit_history_ended", WorkflowMode.Single);
        var row = (await StartAsync(world, Admission(world))).Should().BeOfType<MachineRunDecision.Granted>().Subject.Row;
        await world.ExecuteAsync($"UPDATE automation.workflow_execution_logs SET status = {(int)WorkflowExecutionStatus.Cancelled} WHERE id = '{row.ExecutionId}'");

        var commit = () => world.Store.CommitAsync(ParkCommit(world, row, "key", [9]));

        (await commit.Should().ThrowAsync<WorkflowHistoryWriteException>()).Which.Code.Should().Be(WorkflowHistoryWriteRules.RunNotRunning);
        (await world.Store.FindAsync(row.ExecutionId))!.Row.Should().Be(row);
        (await world.StepNodesAsync(row.ExecutionId)).Should().BeEmpty();
    }

    private static MachineRunAdmission Admission(World world) => new(
        Guid.NewGuid(), world.WorkflowId, Image(1), "{}", Owner, null, WorkflowStartKind.Manual, WorkflowTraceMode.Full, true, Now, Pinned(world.WorkflowId));

    private static Task<MachineRunDecision> StartAsync(World world, MachineRunAdmission admission) => world.Store.StartAsync(admission, Now, world.Opening);

    private static async Task<IReadOnlyList<MachineRunDecision>> StartBlockedTogetherAsync(World world, int count)
    {
        await using var held = await HeldLock.TakeAsync(world.ConnectionString, BudgetLockSql(world.WorkflowId));
        var starts = Enumerable.Range(0, count).Select(_ => Task.Run(() => StartAsync(world, Admission(world)))).ToList();
        await WaitUntilBlockedAsync(world.ConnectionString, count);
        await held.ReleaseAsync();
        return await Task.WhenAll(starts);
    }

    private sealed class LostCommitAnswer : DbTransactionInterceptor
    {
        public bool Armed { get; set; }

        public override Task TransactionCommittedAsync(DbTransaction transaction, TransactionEndEventData eventData, CancellationToken cancellationToken = default)
        {
            if (!Armed)
                return Task.CompletedTask;
            Armed = false;
            throw new IOException("the connection was lost");
        }
    }
}
