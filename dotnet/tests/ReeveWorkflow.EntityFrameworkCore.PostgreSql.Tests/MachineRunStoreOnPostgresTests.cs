using System.Text;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using ReeveWorkflow.Core.Hosting;
using ReeveWorkflow.Core.Model;
using ReeveWorkflow.EntityFrameworkCore;
using ReeveWorkflow.EntityFrameworkCore.PostgreSql;

namespace ReeveWorkflow.EntityFrameworkCore.PostgreSql.Tests;

[Collection(PostgresCollection.Name), DropTestDatabases]
[Trait("Category", "Docker")]
public sealed partial class MachineRunStoreOnPostgresTests(PostgresServer server)
{
    private static readonly DateTimeOffset Now = new(2026, 12, 21, 10, 0, 0, TimeSpan.Zero);

    private static readonly Guid Owner = Guid.Parse("55555555-5555-5555-5555-555555555555");

    private static readonly MachineRunTarget Walking = new MachineRunTarget.Running();

    private static readonly MachineRunTarget Completed = new MachineRunTarget.Finished(MachineRunOutcome.Completed);

    [Fact]
    public async Task A_run_is_admitted_and_read_back_with_its_image_and_cursor_byte_for_byte_and_a_second_admission_is_refused_by_name()
    {
        var world = await WorldAsync("store_roundtrip", WorkflowMode.Single);
        var image = Encoding.UTF8.GetBytes("""{"b":2,"a":{"z":1,"y":[3,2,1]}}""");
        var automation = Guid.NewGuid();
        var id = Guid.NewGuid();

        await world.Store.AdmitAsync(new MachineRunAdmission(
            id, world.WorkflowId, image, """{"cursor":1}""", Owner, automation, WorkflowStartKind.Trigger, WorkflowTraceMode.Errors, true, Now, Pinned(world.WorkflowId)));

        var found = (await world.Store.FindAsync(id))!;
        found.Image.Should().Equal(image);
        found.HistoryCursorJson.Should().Be("""{"cursor":1}""");
        found.Row.Should().BeEquivalentTo(new
        {
            ExecutionId = id, WorkflowId = world.WorkflowId, State = MachineRunState.Admitted, ParkedKind = (MachineRunParkedKind?)null,
            Outcome = (MachineRunOutcome?)null, Revision = 1L, WaitSequence = 0L, OwnerUserId = Owner, AutomationId = (Guid?)automation,
            StartKind = WorkflowStartKind.Trigger, TraceMode = WorkflowTraceMode.Errors, RecordLogEntries = true, AdmittedAt = Now,
            GrantedAt = (DateTimeOffset?)null, FinishedAt = (DateTimeOffset?)null,
        });
        var again = async () => await world.Store.AdmitAsync(new MachineRunAdmission(
            id, world.WorkflowId, [1], "{}", Owner, null, WorkflowStartKind.Manual, WorkflowTraceMode.Full, false, Now, Pinned(world.WorkflowId)));
        (await again.Should().ThrowAsync<MachineRunStoreException>()).Which.Code.Should().Be(MachineRunStoreRules.RunExists);
        (await world.Store.FindAsync(id))!.Image.Should().Equal(image);
        (await world.Store.FindAsync(Guid.NewGuid())).Should().BeNull();
    }

    [Fact]
    public async Task The_update_instant_of_a_row_is_that_of_its_last_commit()
    {
        var world = await WorldAsync("store_updated_at", WorkflowMode.Single);
        var id = (await AdmitAsync(world, 1))[0];
        var granted = (await world.Store.DecideAsync(id, Now.AddMinutes(1), world.Opening)).Should().BeOfType<MachineRunDecision.Granted>().Subject;

        var committed = await world.Store.CommitAsync(new MachineRunCommit(id, granted.Row.Revision, [1], Walking, null, Now.AddMinutes(2)));

        granted.Row.UpdatedAt.Should().Be(Now.AddMinutes(1));
        committed.Should().BeOfType<MachineRunCommitResult.Committed>().Which.Row.UpdatedAt.Should().Be(Now.AddMinutes(2));
        (await world.Store.ListAsync(new MachineRunQuery())).Rows.Single().UpdatedAt.Should().Be(Now.AddMinutes(2));
    }

    [Fact]
    public async Task Unfinished_runs_list_in_admission_order_for_one_workflow_or_all()
    {
        var world = await WorldAsync("store_list", WorkflowMode.Parallel, concurrent: 5);
        var ids = await AdmitAsync(world, 3);
        await world.Store.DecideAsync(ids[1], Now, world.Opening);
        await world.Store.CancelPendingAsync(ids[2], Now);

        (await world.Store.ListUnfinishedAsync(world.WorkflowId)).Select(row => row.ExecutionId).Should().Equal(ids[0], ids[1]);
        (await world.Store.ListUnfinishedAsync(null)).Select(row => row.ExecutionId).Should().Equal(ids[0], ids[1]);
        (await world.Store.ListUnfinishedAsync(Guid.NewGuid())).Should().BeEmpty();
    }

    [Fact]
    public async Task Single_mode_grants_exactly_one_of_many_concurrent_starts_and_skips_the_rest()
    {
        var world = await WorldAsync("store_single_race", WorkflowMode.Single, budgetRow: false);
        var ids = await AdmitAsync(world, 8);

        var decisions = await DecideBlockedTogetherAsync(world, ids);

        decisions.OfType<MachineRunDecision.Granted>().Should().ContainSingle();
        decisions.OfType<MachineRunDecision.Refused>().Should().HaveCount(7).And.OnlyContain(
            refused => refused.Refusal == MachineRunRefusal.Skipped && refused.Reason == "single_mode_already_running");
        (await world.Store.ListUnfinishedAsync(world.WorkflowId)).Should().ContainSingle().Which.State.Should().Be(MachineRunState.Running);
        foreach (var refused in decisions.OfType<MachineRunDecision.Refused>())
            (await world.Store.FindAsync(refused.Row.ExecutionId)).Should().BeNull();
    }

    [Fact]
    public async Task Parallel_mode_grants_the_capacity_and_drops_the_rest()
    {
        var world = await WorldAsync("store_parallel_race", WorkflowMode.Parallel, concurrent: 3);
        var ids = await AdmitAsync(world, 8);

        var decisions = await DecideBlockedTogetherAsync(world, ids);

        decisions.OfType<MachineRunDecision.Granted>().Should().HaveCount(3);
        decisions.OfType<MachineRunDecision.Refused>().Should().HaveCount(5).And.OnlyContain(
            refused => refused.Refusal == MachineRunRefusal.Dropped && refused.Reason == "concurrency_limit_reached");
        (await world.Store.ListUnfinishedAsync(world.WorkflowId)).Should().HaveCount(3).And.OnlyContain(row => row.State == MachineRunState.Running);
    }

    [Theory]
    [InlineData(WorkflowOverflowBehavior.Drop, MachineRunRefusal.Dropped)]
    [InlineData(WorkflowOverflowBehavior.Error, MachineRunRefusal.Errored)]
    public async Task Queued_mode_grants_the_places_queues_up_to_the_bound_and_refuses_the_rest_as_the_overflow_behaviour_says(
        WorkflowOverflowBehavior overflow, MachineRunRefusal refusal)
    {
        var world = await WorldAsync($"store_queued_race_{overflow}".ToLowerInvariant(), WorkflowMode.Queued, concurrent: 2, queued: 3, overflow: overflow);
        var ids = await AdmitAsync(world, 8);

        var decisions = await DecideBlockedTogetherAsync(world, ids);

        decisions.OfType<MachineRunDecision.Granted>().Should().HaveCount(2);
        decisions.OfType<MachineRunDecision.Queued>().Should().HaveCount(3);
        decisions.OfType<MachineRunDecision.Refused>().Should().HaveCount(3).And.OnlyContain(
            refused => refused.Refusal == refusal && refused.Reason == "queue_full");
        var rows = await world.Store.ListUnfinishedAsync(world.WorkflowId);
        rows.Count(row => row.State == MachineRunState.Running).Should().Be(2);
        rows.Count(row => row.State == MachineRunState.Queued).Should().Be(3);
    }

    [Fact]
    public async Task Concurrent_promotions_never_grant_more_than_the_free_places_and_grant_in_admission_order_opening_each_history_once()
    {
        var world = await WorldAsync("store_promote_race", WorkflowMode.Queued, concurrent: 2, queued: 10);
        var ids = await AdmitAsync(world, 6);
        var running = new List<MachineRunRow>();
        foreach (var id in ids)
            if (await world.Store.DecideAsync(id, Now, world.Opening) is MachineRunDecision.Granted granted)
                running.Add(granted.Row);
        running.Should().HaveCount(2);
        foreach (var row in running)
            (await world.Store.CommitAsync(new MachineRunCommit(row.ExecutionId, row.Revision, [1], Completed, null, Now)))
                .Should().BeOfType<MachineRunCommitResult.Committed>().Which.PlaceReleased.Should().BeTrue();

        await using var held = await HeldLock.TakeAsync(world.ConnectionString, BudgetLockSql(world.WorkflowId));
        var promotions = Enumerable.Range(0, 4).Select(_ => Task.Run(() => world.Store.PromoteAsync(world.WorkflowId, Now, world.Opening))).ToList();
        await WaitUntilBlockedAsync(world.ConnectionString, 4);
        await held.ReleaseAsync();
        var results = await Task.WhenAll(promotions);

        var promoted = results.SelectMany(result => result.Granted).ToList();
        promoted.Select(grant => grant.Row.ExecutionId).Should().Equal(ids[2], ids[3]);
        promoted.Should().OnlyContain(grant => grant.From == MachineRunState.Queued && grant.Row.State == MachineRunState.Running);
        (await world.Store.ListUnfinishedAsync(world.WorkflowId)).Count(row => row.State == MachineRunState.Running).Should().Be(2);
        foreach (var id in ids[2..4])
            (await world.CountAsync($"SELECT count(*) FROM automation.workflow_execution_logs WHERE id = '{id}'")).Should().Be(1);
        foreach (var id in ids[4..])
            (await world.CountAsync($"SELECT count(*) FROM automation.workflow_execution_logs WHERE id = '{id}'")).Should().Be(0);
    }

    [Fact]
    public async Task A_wake_and_a_new_start_in_single_mode_do_not_both_take_the_place()
    {
        var world = await WorldAsync("store_wake_race", WorkflowMode.Single);
        var parked = await ParkedOnTriggerAsync(world, "wake-key");
        var starting = (await AdmitAsync(world, 1))[0];

        await using var held = await HeldLock.TakeAsync(world.ConnectionString, BudgetLockSql(world.WorkflowId));
        var wake = Task.Run(() => world.Store.CommitAsync(new MachineRunCommit(parked.ExecutionId, parked.Revision, [2], Walking, null, Now)));
        var start = Task.Run(() => world.Store.DecideAsync(starting, Now, world.Opening));
        await WaitUntilBlockedAsync(world.ConnectionString, 2);
        await held.ReleaseAsync();
        var woken = await wake;
        var started = await start;

        (woken, started).Should().Match<(MachineRunCommitResult, MachineRunDecision)>(outcome =>
            (outcome.Item1 is MachineRunCommitResult.Committed && outcome.Item2 is MachineRunDecision.Refused)
            || (outcome.Item1 is MachineRunCommitResult.PlaceTaken && outcome.Item2 is MachineRunDecision.Granted));
        (await world.Store.ListUnfinishedAsync(world.WorkflowId)).Count(row => row.State == MachineRunState.Running).Should().Be(1);
    }

    [Fact]
    public async Task Restart_mode_supersedes_the_holder_keeps_only_the_newest_start_and_holds_a_wake_back_while_a_start_is_pending()
    {
        var world = await WorldAsync("store_restart", WorkflowMode.Restart);
        var ids = await AdmitAsync(world, 4);

        var first = (await world.Store.DecideAsync(ids[0], Now, world.Opening)).Should().BeOfType<MachineRunDecision.Granted>().Subject;
        var second = (await world.Store.DecideAsync(ids[1], Now, world.Opening)).Should().BeOfType<MachineRunDecision.RestartPending>().Subject;
        second.Superseding.Should().Equal(ids[0]);
        var third = (await world.Store.DecideAsync(ids[2], Now, world.Opening)).Should().BeOfType<MachineRunDecision.RestartPending>().Subject;
        third.StoodAside.Select(row => row.ExecutionId).Should().Equal(ids[1]);
        third.StoodAside.Single().State.Should().Be(MachineRunState.RestartPending);
        (await world.Store.FindAsync(ids[1])).Should().BeNull();

        (await world.Store.CommitAsync(new MachineRunCommit(ids[0], first.Row.Revision, [1], Completed, null, Now)))
            .Should().BeOfType<MachineRunCommitResult.Committed>().Which.PlaceReleased.Should().BeTrue();
        var promotion = await world.Store.PromoteAsync(world.WorkflowId, Now, world.Opening);
        var restarted = promotion.Granted.Should().ContainSingle().Subject;
        restarted.Row.ExecutionId.Should().Be(ids[2]);
        restarted.From.Should().Be(MachineRunState.RestartPending);
        promotion.StoodAside.Should().BeEmpty();

        var running = (await world.Store.FindAsync(ids[2]))!.Row;
        var parked = (await world.Store.CommitAsync(new MachineRunCommit(
            ids[2], running.Revision, [2], new MachineRunTarget.Parked(MachineRunParkedKind.Trigger, ["k"]), null, Now)))
            .Should().BeOfType<MachineRunCommitResult.Committed>().Subject;
        parked.PlaceReleased.Should().BeTrue();
        var wake = new MachineRunCommit(ids[2], parked.Row.Revision, [3], Walking, null, Now);
        (await world.Store.CommitAsync(wake)).Should().BeOfType<MachineRunCommitResult.PlaceTaken>().Which.Current.State.Should().Be(MachineRunState.Parked);
        (await world.Store.FindAsync(ids[2]))!.Image.Should().Equal([2]);
    }

    [Fact]
    public async Task Of_two_commits_with_the_same_expected_revision_one_wins_and_nothing_of_the_loser_is_written()
    {
        var world = await WorldAsync("store_etag", WorkflowMode.Parallel, concurrent: 3);
        var id = (await AdmitAsync(world, 1))[0];
        var granted = (await world.Store.DecideAsync(id, Now, world.Opening)).Should().BeOfType<MachineRunDecision.Granted>().Subject;
        var left = ParkCommit(world, granted.Row, "left", [10]);
        var right = ParkCommit(world, granted.Row, "right", [20]);

        await using var held = await HeldLock.TakeAsync(world.ConnectionString, $"SELECT 1 FROM automation.machine_runs WHERE execution_id = '{id}' FOR UPDATE");
        var commits = new[] { left, right }.Select(commit => Task.Run(() => world.Store.CommitAsync(commit))).ToList();
        await WaitUntilBlockedAsync(world.ConnectionString, 2);
        await held.ReleaseAsync();
        var results = await Task.WhenAll(commits);

        results.OfType<MachineRunCommitResult.Committed>().Should().ContainSingle();
        results.OfType<MachineRunCommitResult.Conflict>().Should().ContainSingle().Which.Current.Revision.Should().Be(granted.Row.Revision + 1);
        var winner = results[0] is MachineRunCommitResult.Committed ? left : right;
        var winnerKey = ((MachineRunTarget.Parked)winner.Target).Keys.Single();
        (await world.Store.FindAsync(id))!.Image.Should().Equal(winner.Image);
        (await world.Store.FindWaitersAsync(["left", "right"])).Select(waiter => waiter.Key).Should().Equal(winnerKey);
        (await world.StepNodesAsync(id)).Should().Equal(winnerKey);
        (await world.Store.FindAsync(id))!.HistoryCursorJson.Should().Be($"cursor-{winnerKey}");
    }

    [Fact]
    public async Task A_commit_whose_history_cannot_be_staged_leaves_the_row_the_image_and_the_wait_index_unchanged()
    {
        var world = await WorldAsync("store_one_transaction", WorkflowMode.Parallel, concurrent: 3);
        var id = (await AdmitAsync(world, 1))[0];
        var granted = (await world.Store.DecideAsync(id, Now, world.Opening)).Should().BeOfType<MachineRunDecision.Granted>().Subject;
        await world.ExecuteAsync($"DELETE FROM automation.workflow_execution_logs WHERE id = '{id}'");
        var before = (await world.Store.FindAsync(id))!;

        var commit = async () => await world.Store.CommitAsync(ParkCommit(world, granted.Row, "key", [9]));

        (await commit.Should().ThrowAsync<WorkflowHistoryWriteException>()).Which.Code.Should().Be(WorkflowHistoryWriteRules.RunMissing);
        var after = (await world.Store.FindAsync(id))!;
        after.Row.Should().Be(before.Row);
        after.Image.Should().Equal(before.Image);
        after.HistoryCursorJson.Should().Be(before.HistoryCursorJson);
        (await world.Store.FindWaitersAsync(["key"])).Should().BeEmpty();
    }

    [Fact]
    public async Task The_wait_index_follows_the_park_with_the_next_sequence_and_empties_when_the_run_leaves_the_park()
    {
        var world = await WorldAsync("store_wait_index", WorkflowMode.Parallel, concurrent: 3);
        var id = (await AdmitAsync(world, 1))[0];
        var granted = (await world.Store.DecideAsync(id, Now, world.Opening)).Should().BeOfType<MachineRunDecision.Granted>().Subject;

        var parked = await CommitAsync(world, id, granted.Row.Revision, new MachineRunTarget.Parked(MachineRunParkedKind.Trigger, ["a", "b"]));
        parked.Row.Should().Match<MachineRunRow>(row => row.State == MachineRunState.Parked && row.ParkedKind == MachineRunParkedKind.Trigger && row.WaitSequence == 1);
        (await world.Store.FindWaitersAsync(["a"])).Should().Equal(new MachineRunWaiter(id, world.WorkflowId, "a", 1));
        (await world.Store.FindWaitersAsync(["a", "c", "b"])).Select(waiter => waiter.Key).Should().Equal("a", "b");
        (await world.Store.FindWaitersAsync(["c"])).Should().BeEmpty();
        (await world.Store.FindWaitersAsync([])).Should().BeEmpty();

        var again = await CommitAsync(world, id, parked.Row.Revision, new MachineRunTarget.Parked(MachineRunParkedKind.Trigger, ["ignored"]));
        again.Row.Should().Match<MachineRunRow>(row => row.WaitSequence == 1 && row.Revision == parked.Row.Revision + 1);
        (await world.Store.FindWaitersAsync(["a", "b", "ignored"])).Select(waiter => waiter.Key).Should().Equal("a", "b");

        var woken = await CommitAsync(world, id, again.Row.Revision, Walking);
        woken.Row.State.Should().Be(MachineRunState.Running);
        (await world.Store.FindWaitersAsync(["a", "b"])).Should().BeEmpty();

        var second = await CommitAsync(world, id, woken.Row.Revision, new MachineRunTarget.Parked(MachineRunParkedKind.Recheck, ["c"]));
        second.Row.WaitSequence.Should().Be(2);
        (await world.Store.FindWaitersAsync(["a", "c"])).Should().Equal(new MachineRunWaiter(id, world.WorkflowId, "c", 2));

        var finished = await CommitAsync(world, id, second.Row.Revision, new MachineRunTarget.Finished(MachineRunOutcome.Failed));
        finished.PlaceReleased.Should().BeFalse();
        finished.Row.Should().Match<MachineRunRow>(row => row.State == MachineRunState.Finished && row.Outcome == MachineRunOutcome.Failed && row.FinishedAt == Now && row.ParkedKind == null);
        (await world.Store.FindWaitersAsync(["c"])).Should().BeEmpty();
        (await world.CountAsync("SELECT count(*) FROM automation.machine_run_waits")).Should().Be(0);
    }

    [Fact]
    public async Task A_grant_opens_the_history_row_as_running_and_stores_the_cursor_the_opening_returned()
    {
        var world = await WorldAsync("store_opening", WorkflowMode.Single);
        var id = (await AdmitAsync(world, 1))[0];

        var granted = (await world.Store.DecideAsync(id, Now, world.Opening)).Should().BeOfType<MachineRunDecision.Granted>().Subject;

        granted.Row.Should().Match<MachineRunRow>(row => row.State == MachineRunState.Running && row.GrantedAt == Now && row.Revision == 2);
        (await world.CountAsync($"SELECT count(*) FROM automation.workflow_execution_logs WHERE id = '{id}' AND status = {(int)WorkflowExecutionStatus.Running}")).Should().Be(1);
        (await world.Store.FindAsync(id))!.HistoryCursorJson.Should().Be("opened");
    }

    [Fact]
    public async Task An_opening_that_throws_rolls_the_grant_back_and_the_exception_propagates()
    {
        var world = await WorldAsync("store_opening_throws", WorkflowMode.Single);
        var id = (await AdmitAsync(world, 1))[0];

        var decide = async () => await world.Store.DecideAsync(id, Now, _ => throw new InvalidOperationException("opening failed"));

        (await decide.Should().ThrowAsync<InvalidOperationException>()).Which.Message.Should().Be("opening failed");
        (await world.Store.FindAsync(id))!.Row.Should().Match<MachineRunRow>(row => row.State == MachineRunState.Admitted && row.Revision == 1);
        (await world.Store.DecideAsync(id, Now, world.Opening)).Should().BeOfType<MachineRunDecision.Granted>();
    }

    [Fact]
    public async Task A_run_decided_twice_is_already_decided_and_an_unknown_run_is_missing()
    {
        var world = await WorldAsync("store_decided", WorkflowMode.Single);
        var id = (await AdmitAsync(world, 1))[0];
        await world.Store.DecideAsync(id, Now, world.Opening);

        (await world.Store.DecideAsync(id, Now, world.Opening)).Should().BeOfType<MachineRunDecision.AlreadyDecided>().Which.Row.State.Should().Be(MachineRunState.Running);
        (await world.Store.DecideAsync(Guid.NewGuid(), Now, world.Opening)).Should().BeOfType<MachineRunDecision.Missing>();
        (await world.Store.PromoteAsync(Guid.NewGuid(), Now, world.Opening)).Granted.Should().BeEmpty();
    }

    [Fact]
    public async Task Cancelling_a_pending_run_finishes_it_as_cancelled_and_a_granted_or_unknown_run_is_left_alone()
    {
        var world = await WorldAsync("store_cancel", WorkflowMode.Queued, concurrent: 1, queued: 5);
        var ids = await AdmitAsync(world, 3);
        await world.Store.DecideAsync(ids[0], Now, world.Opening);
        await world.Store.DecideAsync(ids[1], Now, world.Opening);

        var cancelled = (await world.Store.CancelPendingAsync(ids[1], Now.AddSeconds(5))).Should().BeOfType<MachineRunCancellation.Cancelled>().Subject;
        cancelled.Row.Should().Match<MachineRunRow>(row => row.State == MachineRunState.Finished && row.Outcome == MachineRunOutcome.Cancelled
            && row.FinishedAt == Now.AddSeconds(5) && row.Revision == 3);
        (await world.Store.CancelPendingAsync(ids[0], Now)).Should().BeOfType<MachineRunCancellation.NotPending>().Which.Row.State.Should().Be(MachineRunState.Running);
        (await world.Store.CancelPendingAsync(ids[1], Now)).Should().BeOfType<MachineRunCancellation.NotPending>().Which.Row.State.Should().Be(MachineRunState.Finished);
        (await world.Store.CancelPendingAsync(ids[2], Now)).Should().BeOfType<MachineRunCancellation.Cancelled>();
        (await world.Store.CancelPendingAsync(Guid.NewGuid(), Now)).Should().BeOfType<MachineRunCancellation.Missing>();
        (await world.CountAsync("SELECT count(*) FROM automation.workflow_execution_logs")).Should().Be(1);
    }

    [Fact]
    public async Task A_sleeping_run_keeps_its_place_in_single_mode_and_a_parked_trigger_gives_it_up()
    {
        var world = await WorldAsync("store_sleep", WorkflowMode.Single);
        var ids = await AdmitAsync(world, 3);
        var granted = (await world.Store.DecideAsync(ids[0], Now, world.Opening)).Should().BeOfType<MachineRunDecision.Granted>().Subject;
        var sleeping = await CommitAsync(world, ids[0], granted.Row.Revision, new MachineRunTarget.Parked(MachineRunParkedKind.Sleep, []));
        sleeping.PlaceReleased.Should().BeFalse();

        (await world.Store.DecideAsync(ids[1], Now, world.Opening)).Should().BeOfType<MachineRunDecision.Refused>()
            .Which.Reason.Should().Be("single_mode_parked_sleep");
        var woken = await CommitAsync(world, ids[0], sleeping.Row.Revision, Walking);
        var parked = await CommitAsync(world, ids[0], woken.Row.Revision, new MachineRunTarget.Parked(MachineRunParkedKind.Trigger, ["k"]));
        parked.PlaceReleased.Should().BeTrue();

        (await world.Store.DecideAsync(ids[2], Now, world.Opening)).Should().BeOfType<MachineRunDecision.Granted>();
    }

    [Fact]
    public async Task A_sleeping_run_that_finishes_releases_its_place()
    {
        var world = await WorldAsync("store_sleep_finish", WorkflowMode.Single);
        var id = (await AdmitAsync(world, 1))[0];
        var granted = (await world.Store.DecideAsync(id, Now, world.Opening)).Should().BeOfType<MachineRunDecision.Granted>().Subject;
        var sleeping = await CommitAsync(world, id, granted.Row.Revision, new MachineRunTarget.Parked(MachineRunParkedKind.Sleep, []));

        (await CommitAsync(world, id, sleeping.Row.Revision, Completed)).PlaceReleased.Should().BeTrue();
    }

    [Fact]
    public async Task Moves_the_stored_state_does_not_allow_are_refused_by_name_and_write_nothing()
    {
        var world = await WorldAsync("store_refusals", WorkflowMode.Parallel, concurrent: 3);
        var ids = await AdmitAsync(world, 2);
        var admitted = (await world.Store.FindAsync(ids[0]))!.Row;

        var fromAdmitted = async () => await world.Store.CommitAsync(new MachineRunCommit(ids[0], admitted.Revision, [7], Walking, null, Now));
        (await fromAdmitted.Should().ThrowAsync<MachineRunStoreException>()).Which.Code.Should().Be(MachineRunStoreRules.TransitionInvalid);
        (await world.Store.FindAsync(ids[0]))!.Image.Should().Equal(Image(0));

        var granted = (await world.Store.DecideAsync(ids[1], Now, world.Opening)).Should().BeOfType<MachineRunDecision.Granted>().Subject;
        var sleeping = await CommitAsync(world, ids[1], granted.Row.Revision, new MachineRunTarget.Parked(MachineRunParkedKind.Sleep, []));
        var sleepToTrigger = async () => await world.Store.CommitAsync(
            new MachineRunCommit(ids[1], sleeping.Row.Revision, [7], new MachineRunTarget.Parked(MachineRunParkedKind.Trigger, ["k"]), null, Now));
        (await sleepToTrigger.Should().ThrowAsync<MachineRunStoreException>()).Which.Code.Should().Be(MachineRunStoreRules.TransitionInvalid);
        (await world.Store.FindAsync(ids[1]))!.Row.Should().Be(sleeping.Row);
        (await world.Store.FindWaitersAsync(["k"])).Should().BeEmpty();
    }

    [Fact]
    public async Task A_commit_that_says_it_is_no_wake_is_refused_when_it_wakes_and_still_gets_a_conflict_or_missing_first()
    {
        var world = await WorldAsync("store_no_wake", WorkflowMode.Single);
        var parked = await ParkedOnTriggerAsync(world, "k");
        var claim = new MachineRunCommit(parked.ExecutionId, parked.Revision, [7], Walking, null, Now) { MayWake = false };

        var woken = async () => await world.Store.CommitAsync(claim);

        (await woken.Should().ThrowAsync<MachineRunStoreException>()).Which.Code.Should().Be(MachineRunStoreRules.TransitionInvalid);
        (await world.Store.FindAsync(parked.ExecutionId))!.Row.Should().Be(parked);
        (await world.Store.CommitAsync(claim with { ExpectedRevision = parked.Revision - 1 })).Should().BeOfType<MachineRunCommitResult.Conflict>();
        (await world.Store.CommitAsync(claim with { ExecutionId = Guid.NewGuid() })).Should().BeOfType<MachineRunCommitResult.Missing>();
    }

    [Fact]
    public async Task A_decision_about_a_run_that_is_not_stored_answers_missing_and_leaves_no_budget_row()
    {
        var world = await WorldAsync("store_decide_missing", WorkflowMode.Single, budgetRow: false);

        (await world.Store.DecideAsync(Guid.NewGuid(), Now, world.Opening)).Should().BeOfType<MachineRunDecision.Missing>();

        (await world.CountAsync("SELECT count(*) FROM automation.machine_run_budgets")).Should().Be(0);
    }

    [Fact]
    public async Task A_stale_writer_gets_a_conflict_before_a_transition_refusal_and_an_unknown_run_is_missing()
    {
        var world = await WorldAsync("store_conflict_first", WorkflowMode.Parallel, concurrent: 3);
        var ids = await AdmitAsync(world, 2);
        var granted = (await world.Store.DecideAsync(ids[1], Now, world.Opening)).Should().BeOfType<MachineRunDecision.Granted>().Subject;

        var staleFromAdmitted = await world.Store.CommitAsync(new MachineRunCommit(ids[0], 5, [7], Walking, null, Now));
        var staleFromRunning = await world.Store.CommitAsync(
            new MachineRunCommit(ids[1], granted.Row.Revision - 1, [7], new MachineRunTarget.Parked(MachineRunParkedKind.Sleep, []), null, Now));
        var unknown = await world.Store.CommitAsync(new MachineRunCommit(Guid.NewGuid(), 1, [7], Walking, null, Now));

        staleFromAdmitted.Should().BeOfType<MachineRunCommitResult.Conflict>().Which.Current.State.Should().Be(MachineRunState.Admitted);
        staleFromRunning.Should().BeOfType<MachineRunCommitResult.Conflict>().Which.Current.Should().Be(granted.Row);
        unknown.Should().BeOfType<MachineRunCommitResult.Missing>();
        (await world.Store.FindAsync(ids[1]))!.Row.Should().Be(granted.Row);
    }

    [Fact]
    public async Task A_commit_with_a_history_batch_for_another_run_is_refused_by_name_before_anything_is_staged()
    {
        var world = await WorldAsync("store_history_mismatch", WorkflowMode.Parallel, concurrent: 3);
        var ids = await AdmitAsync(world, 2);
        var granted = (await world.Store.DecideAsync(ids[0], Now, world.Opening)).Should().BeOfType<MachineRunDecision.Granted>().Subject;
        var other = ParkCommit(world, granted.Row with { ExecutionId = ids[1] }, "key", [9]);

        var commit = async () => await world.Store.CommitAsync(other with { ExecutionId = ids[0], ExpectedRevision = granted.Row.Revision });

        (await commit.Should().ThrowAsync<MachineRunStoreException>()).Which.Code.Should().Be(MachineRunStoreRules.HistoryRunMismatch);
        (await world.Store.FindAsync(ids[0]))!.Row.Should().Be(granted.Row);
        (await world.StepNodesAsync(ids[0])).Should().BeEmpty();
        (await world.StepNodesAsync(ids[1])).Should().BeEmpty();
    }

    [Fact]
    public async Task An_opening_that_returns_the_batch_of_another_run_or_a_batch_with_no_row_is_refused_by_name_and_rolls_the_grant_back()
    {
        var world = await WorldAsync("store_opening_refused", WorkflowMode.Parallel, concurrent: 3);
        var id = (await AdmitAsync(world, 1))[0];

        var otherRun = async () => await world.Store.DecideAsync(id, Now, snapshot => world.Opening(snapshot) with
        {
            Batch = world.Opening(snapshot).Batch with { RunId = Guid.NewGuid() },
        });
        var noRow = async () => await world.Store.DecideAsync(id, Now, snapshot => world.Opening(snapshot) with
        {
            Batch = world.Opening(snapshot).Batch with { Opened = null },
        });

        (await otherRun.Should().ThrowAsync<MachineRunStoreException>()).Which.Code.Should().Be(MachineRunStoreRules.HistoryRunMismatch);
        (await noRow.Should().ThrowAsync<MachineRunStoreException>()).Which.Code.Should().Be(MachineRunStoreRules.OpeningNotOpened);
        (await world.Store.FindAsync(id))!.Row.Should().Match<MachineRunRow>(row => row.State == MachineRunState.Admitted && row.Revision == 1);
        (await world.CountAsync("SELECT count(*) FROM automation.workflow_execution_logs")).Should().Be(0);
    }

    [Fact]
    public async Task Admitting_a_run_of_a_workflow_that_does_not_exist_is_refused_by_name()
    {
        var world = await WorldAsync("store_workflow_missing", WorkflowMode.Single);
        var id = Guid.NewGuid();

        var admit = async () => await world.Store.AdmitAsync(new MachineRunAdmission(
            id, Guid.NewGuid(), [1], "{}", Owner, null, WorkflowStartKind.Manual, WorkflowTraceMode.Full, false, Now, Pinned(Guid.NewGuid())));

        (await admit.Should().ThrowAsync<MachineRunStoreException>()).Which.Code.Should().Be(MachineRunStoreRules.WorkflowMissing);
        (await world.Store.FindAsync(id)).Should().BeNull();
        world.Metrics.ImageSizes.Should().BeEmpty();
    }

    [Theory]
    [InlineData(MachineRunParkedKind.Trigger, new string[0])]
    [InlineData(MachineRunParkedKind.Sleep, new[] { "k" })]
    [InlineData(MachineRunParkedKind.Trigger, new[] { "a", "a" })]
    [InlineData(MachineRunParkedKind.Recheck, new[] { "a", " " })]
    public async Task Wait_keys_that_do_not_fit_the_park_are_refused_by_name_before_anything_is_written(MachineRunParkedKind kind, string[] keys)
    {
        var world = await WorldAsync($"store_keys_{kind}_{keys.Length}".ToLowerInvariant(), WorkflowMode.Parallel, concurrent: 3);
        var id = (await AdmitAsync(world, 1))[0];
        var granted = (await world.Store.DecideAsync(id, Now, world.Opening)).Should().BeOfType<MachineRunDecision.Granted>().Subject;

        var park = async () => await world.Store.CommitAsync(
            new MachineRunCommit(id, granted.Row.Revision, [7], new MachineRunTarget.Parked(kind, keys), null, Now));

        (await park.Should().ThrowAsync<MachineRunStoreException>()).Which.Code.Should().Be(MachineRunStoreRules.WaitKeysInvalid);
        (await world.Store.FindAsync(id))!.Row.Should().Be(granted.Row);
    }

    [Fact]
    public async Task The_size_of_every_image_written_is_recorded_and_a_commit_that_writes_nothing_records_nothing()
    {
        var world = await WorldAsync("store_metric", WorkflowMode.Parallel, concurrent: 3);
        var id = Guid.NewGuid();
        await world.Store.AdmitAsync(new MachineRunAdmission(
            id, world.WorkflowId, new byte[5], "{}", Owner, null, WorkflowStartKind.Manual, WorkflowTraceMode.Full, false, Now, Pinned(world.WorkflowId)));
        var granted = (await world.Store.DecideAsync(id, Now, world.Opening)).Should().BeOfType<MachineRunDecision.Granted>().Subject;

        await world.Store.CommitAsync(new MachineRunCommit(id, granted.Row.Revision, new byte[7], Walking, null, Now));
        await world.Store.CommitAsync(new MachineRunCommit(id, granted.Row.Revision, new byte[9], Walking, null, Now));
        await world.Store.CommitAsync(new MachineRunCommit(Guid.NewGuid(), 1, new byte[11], Walking, null, Now));

        world.Metrics.ImageSizes.Should().Equal(5, 7);
    }

    private static IReadOnlyList<MachineRunPin> Pinned(Guid workflowId) => [new MachineRunPin(workflowId, Guid.NewGuid())];

    private static byte[] Image(int index) => Encoding.UTF8.GetBytes($$"""{"run":{{index}}}""");

    private static string BudgetLockSql(Guid workflowId) => $"""
        INSERT INTO automation.machine_run_budgets (workflow_id) VALUES ('{workflowId}') ON CONFLICT DO NOTHING;
        SELECT 1 FROM automation.machine_run_budgets WHERE workflow_id = '{workflowId}' FOR UPDATE
        """;

    private static MachineRunCommit ParkCommit(World world, MachineRunRow row, string key, byte[] image)
    {
        var step = new WorkflowExecutionStep(Guid.NewGuid(), row.ExecutionId, key, "script", Now, Now, 0, WorkflowExecutionStepStatus.Succeeded, 0, null, null, null, null);
        var batch = new WorkflowHistoryBatch(row.ExecutionId, null, null, null, [step], []);
        return new MachineRunCommit(
            row.ExecutionId, row.Revision, image, new MachineRunTarget.Parked(MachineRunParkedKind.Trigger, [key]),
            new MachineRunHistory(batch, $"cursor-{key}"), Now);
    }

    private static async Task<MachineRunCommitResult.Committed> CommitAsync(World world, Guid id, long revision, MachineRunTarget target) =>
        (await world.Store.CommitAsync(new MachineRunCommit(id, revision, [1, 2, 3], target, null, Now)))
            .Should().BeOfType<MachineRunCommitResult.Committed>().Subject;

    private static async Task<List<Guid>> AdmitAsync(World world, int count)
    {
        var ids = new List<Guid>();
        for (var index = 0; index < count; index++)
        {
            var id = Guid.NewGuid();
            await world.Store.AdmitAsync(new MachineRunAdmission(
                id, world.WorkflowId, Image(index), "{}", Owner, null, WorkflowStartKind.Manual, WorkflowTraceMode.Full, true, Now, Pinned(world.WorkflowId)));
            ids.Add(id);
        }

        return ids;
    }

    private static async Task<MachineRunRow> ParkedOnTriggerAsync(World world, string key)
    {
        var id = (await AdmitAsync(world, 1))[0];
        var granted = (await world.Store.DecideAsync(id, Now, world.Opening)).Should().BeOfType<MachineRunDecision.Granted>().Subject;
        return (await CommitAsync(world, id, granted.Row.Revision, new MachineRunTarget.Parked(MachineRunParkedKind.Trigger, [key]))).Row;
    }

    private static async Task<IReadOnlyList<MachineRunDecision>> DecideBlockedTogetherAsync(World world, IReadOnlyList<Guid> ids)
    {
        await using var held = await HeldLock.TakeAsync(world.ConnectionString, BudgetLockSql(world.WorkflowId));
        var decisions = ids.Select(id => Task.Run(() => world.Store.DecideAsync(id, Now, world.Opening))).ToList();
        await WaitUntilBlockedAsync(world.ConnectionString, ids.Count);
        await held.ReleaseAsync();
        return await Task.WhenAll(decisions);
    }

    private static async Task WaitUntilBlockedAsync(string connectionString, int backends)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        while (long.Parse((await ScalarAsync(connectionString,
                   "SELECT count(*) FROM pg_stat_activity WHERE datname = current_database() AND wait_event_type = 'Lock'"))!) < backends)
            await Task.Delay(20, deadline.Token);
    }

    private async Task<World> WorldAsync(string database, WorkflowMode mode, int concurrent = 1, int queued = 10, WorkflowOverflowBehavior overflow = WorkflowOverflowBehavior.Drop, bool budgetRow = true, IInterceptor? interceptor = null)
    {
        var connectionString = await server.CreateDatabaseAsync(database);
        var workflowId = Guid.NewGuid();
        var versionId = Guid.NewGuid();
        var services = new ServiceCollection()
            .AddDbContext<WorkflowDbContext>(options =>
            {
                options.UseNpgsql(connectionString).UseWorkflowPostgreSqlSchema();
                if (interceptor is not null)
                    options.AddInterceptors(interceptor);
            })
            .BuildServiceProvider();
        await using (var scope = services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<WorkflowDbContext>();
            await db.Database.MigrateAsync();
            db.Workflows.Add(new Workflow(workflowId, "run store", null, Guid.NewGuid(), Now));
            await db.SaveChangesAsync();
            db.WorkflowVersions.Add(new WorkflowVersion(versionId, workflowId, 1, "{}", null, null, Guid.NewGuid(), Now, isPublished: true));
            await db.SaveChangesAsync();
        }

        await ExecuteAsync(connectionString, $"""
            UPDATE automation.workflows
            SET mode = {(int)mode}, max_concurrent_runs = {concurrent}, max_queued_runs = {queued}, overflow_behavior = {(int)overflow}
            WHERE id = '{workflowId}'
            """);
        if (budgetRow)
            await ExecuteAsync(connectionString, $"INSERT INTO automation.machine_run_budgets (workflow_id) VALUES ('{workflowId}')");
        var metrics = new RecordingMetrics();
        var store = new EfMachineRunStore(services.GetRequiredService<IServiceScopeFactory>(), metrics);
        return new World(connectionString, workflowId, versionId, store, metrics);
    }

    private static async Task<string?> ScalarAsync(string connectionString, string sql)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(sql, connection);
        return (await command.ExecuteScalarAsync())?.ToString();
    }

    private static async Task ExecuteAsync(string connectionString, string sql)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(sql, connection);
        await command.ExecuteNonQueryAsync();
    }

    private sealed record World(string ConnectionString, Guid WorkflowId, Guid VersionId, EfMachineRunStore Store, RecordingMetrics Metrics)
    {
        public MachineRunHistory Opening(MachineRunSnapshot snapshot)
        {
            var log = new WorkflowExecutionLog(snapshot.Row.ExecutionId, null, WorkflowId, VersionId, null, WorkflowExecutionStatus.Running, Now);
            return new MachineRunHistory(new WorkflowHistoryBatch(snapshot.Row.ExecutionId, log, null, null, [], []), "opened");
        }

        public async Task<long> CountAsync(string sql) => long.Parse((await ScalarAsync(ConnectionString, sql))!);

        public Task ExecuteAsync(string sql) => MachineRunStoreOnPostgresTests.ExecuteAsync(ConnectionString, sql);

        public async Task<IReadOnlyList<string>> StepNodesAsync(Guid executionId)
        {
            await using var connection = new NpgsqlConnection(ConnectionString);
            await connection.OpenAsync();
            await using var command = new NpgsqlCommand($"SELECT \"NodeId\" FROM automation.execution_node_log WHERE \"ExecutionLogId\" = '{executionId}'", connection);
            await using var reader = await command.ExecuteReaderAsync();
            var nodes = new List<string>();
            while (await reader.ReadAsync())
                nodes.Add(reader.GetString(0));
            return nodes;
        }
    }

    private sealed class HeldLock : IAsyncDisposable
    {
        private readonly NpgsqlConnection connection;
        private readonly NpgsqlTransaction transaction;

        private HeldLock(NpgsqlConnection connection, NpgsqlTransaction transaction)
        {
            this.connection = connection;
            this.transaction = transaction;
        }

        public static async Task<HeldLock> TakeAsync(string connectionString, string lockSql)
        {
            var connection = new NpgsqlConnection(connectionString);
            await connection.OpenAsync();
            var transaction = await connection.BeginTransactionAsync();
            await using var command = new NpgsqlCommand(lockSql, connection, transaction);
            await command.ExecuteNonQueryAsync();
            return new HeldLock(connection, transaction);
        }

        public Task ReleaseAsync() => transaction.CommitAsync();

        public async ValueTask DisposeAsync()
        {
            await transaction.DisposeAsync();
            await connection.DisposeAsync();
        }
    }

    private sealed class RecordingMetrics : IWorkflowMetrics
    {
        private readonly List<long> imageSizes = [];

        public IReadOnlyList<long> ImageSizes
        {
            get
            {
                lock (imageSizes)
                    return [.. imageSizes];
            }
        }

        public void RecordRunImageSize(long bytes)
        {
            lock (imageSizes)
                imageSizes.Add(bytes);
        }

        public void RecordExecutionStarted()
        {
        }

        public void RecordExecutionCompleted(string status, double durationSeconds, string? triggerType = null)
        {
        }

        public void RecordNodeError(string blockType, string policy, bool caught, string exceptionType)
        {
        }

        public void RecordSupersession(Guid workflowId, string mode, string outcome)
        {
        }

        public void RecordDebugSession(string outcome)
        {
        }

        public void RecordDebugPauseDuration(double durationSeconds)
        {
        }

        public void RecordSuspensionStarted(string kind)
        {
        }

        public void RecordSuspensionResolved(string kind, string outcome, double durationSeconds)
        {
        }
    }
}
