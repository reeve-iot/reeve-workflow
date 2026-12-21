#pragma warning disable RWMACHINE001

using AwesomeAssertions;
using ReeveWorkflow.Core.Hosting;
using ReeveWorkflow.Core.Model;

namespace ReeveWorkflow.EntityFrameworkCore.Tests;

public sealed class MachineRunBudgetTests
{
    private static long order;

    private static MachineRunBudgetSettings Settings(
        WorkflowMode mode, int concurrent = 1, int queued = 10, WorkflowOverflowBehavior overflow = WorkflowOverflowBehavior.Drop) =>
        new(mode, concurrent, queued, overflow);

    private static MachineRunBudgetRow Row(MachineRunState state, MachineRunParkedKind? kind = null, long? admissionOrder = null) =>
        new(Guid.NewGuid(), state, kind, admissionOrder ?? Interlocked.Increment(ref order));

    private static MachineRunBudgetRow Running() => Row(MachineRunState.Running);

    private static MachineRunBudgetRow Sleeping() => Row(MachineRunState.Parked, MachineRunParkedKind.Sleep);

    private static MachineRunBudgetRow Waiting() => Row(MachineRunState.Parked, MachineRunParkedKind.Trigger);

    private static MachineRunBudgetRow Rechecking() => Row(MachineRunState.Parked, MachineRunParkedKind.Recheck);

    private static MachineRunBudgetRow Queued() => Row(MachineRunState.Queued);

    private static MachineRunBudgetRow Pending() => Row(MachineRunState.RestartPending);

    private static MachineRunBudgetRow Admitted() => Row(MachineRunState.Admitted);

    private static MachineRunBudgetDecision Decide(MachineRunBudgetSettings settings, params MachineRunBudgetRow[] others) =>
        MachineRunBudget.Decide(settings, Row(MachineRunState.Admitted, admissionOrder: 1000), others);

    private static MachineRunBudgetDecision.Refuse Refused(MachineRunRefusal refusal, string reason) => new(refusal, reason);

    [Fact]
    public void Single_grants_a_start_that_finds_no_holder_and_nothing_pending()
    {
        Decide(Settings(WorkflowMode.Single)).Should().BeOfType<MachineRunBudgetDecision.Grant>().Which.StandAside.Should().BeEmpty();
        Decide(Settings(WorkflowMode.Single), Waiting(), Rechecking(), Admitted()).Should().BeOfType<MachineRunBudgetDecision.Grant>();
    }

    [Fact]
    public void Single_skips_a_start_that_finds_a_running_holder()
    {
        Decide(Settings(WorkflowMode.Single), Running()).Should().Be(Refused(MachineRunRefusal.Skipped, MachineRunBudget.SingleAlreadyRunning));
    }

    [Fact]
    public void Single_names_the_parked_sleep_when_the_only_holders_are_sleeping()
    {
        Decide(Settings(WorkflowMode.Single), Sleeping()).Should().Be(Refused(MachineRunRefusal.Skipped, MachineRunBudget.SingleParkedSleep));
        Decide(Settings(WorkflowMode.Single), Sleeping(), Running()).Should().Be(Refused(MachineRunRefusal.Skipped, MachineRunBudget.SingleAlreadyRunning));
    }

    [Theory]
    [InlineData(MachineRunState.Queued)]
    [InlineData(MachineRunState.RestartPending)]
    public void Single_skips_a_start_while_a_run_is_pending_even_with_no_holder(MachineRunState pending)
    {
        Decide(Settings(WorkflowMode.Single), Row(pending)).Should().Be(Refused(MachineRunRefusal.Skipped, MachineRunBudget.SingleAlreadyRunning));
    }

    [Fact]
    public void Restart_grants_with_no_holder_and_stands_every_older_pending_start_aside()
    {
        var older = Pending();
        var alsoOlder = Pending();

        var decision = Decide(Settings(WorkflowMode.Restart), older, alsoOlder, Waiting());

        decision.Should().BeOfType<MachineRunBudgetDecision.Grant>().Which.StandAside.Should().Equal(older.ExecutionId, alsoOlder.ExecutionId);
    }

    [Fact]
    public void Restart_waits_for_every_holder_and_names_them()
    {
        var running = Running();
        var sleeping = Sleeping();
        var older = Pending();

        var decision = Decide(Settings(WorkflowMode.Restart), running, sleeping, older, Waiting());

        var pend = decision.Should().BeOfType<MachineRunBudgetDecision.PendRestart>().Which;
        pend.Superseding.Should().BeEquivalentTo([running.ExecutionId, sleeping.ExecutionId]);
        pend.StandAside.Should().Equal(older.ExecutionId);
    }

    [Theory]
    [InlineData(MachineRunState.RestartPending, null)]
    [InlineData(MachineRunState.Running, null)]
    [InlineData(MachineRunState.Parked, MachineRunParkedKind.Sleep)]
    public void Restart_refuses_a_start_when_a_newer_start_pending_running_or_sleeping_exists(MachineRunState newerState, MachineRunParkedKind? kind)
    {
        var self = Row(MachineRunState.Admitted, admissionOrder: 5);
        var newer = Row(newerState, kind, admissionOrder: 6);

        MachineRunBudget.Decide(Settings(WorkflowMode.Restart), self, [newer])
            .Should().Be(Refused(MachineRunRefusal.Skipped, MachineRunBudget.RestartSuperseded));
    }

    [Theory]
    [InlineData(MachineRunState.Admitted, null)]
    [InlineData(MachineRunState.Queued, null)]
    [InlineData(MachineRunState.Parked, MachineRunParkedKind.Trigger)]
    [InlineData(MachineRunState.Parked, MachineRunParkedKind.Recheck)]
    public void Restart_ignores_a_newer_row_that_is_not_pending_and_holds_no_place(MachineRunState newerState, MachineRunParkedKind? kind)
    {
        var self = Row(MachineRunState.Admitted, admissionOrder: 5);
        var newer = Row(newerState, kind, admissionOrder: 6);

        MachineRunBudget.Decide(Settings(WorkflowMode.Restart), self, [newer]).Should().BeOfType<MachineRunBudgetDecision.Grant>();
    }

    [Fact]
    public void Restart_does_not_refuse_for_an_older_holder_it_supersedes()
    {
        var self = Row(MachineRunState.Admitted, admissionOrder: 5);
        var older = Row(MachineRunState.Running, admissionOrder: 4);

        MachineRunBudget.Decide(Settings(WorkflowMode.Restart), self, [older]).Should().BeOfType<MachineRunBudgetDecision.PendRestart>();
    }

    [Theory]
    [InlineData(0, true)]
    [InlineData(2, true)]
    [InlineData(3, false)]
    [InlineData(4, false)]
    public void Parallel_grants_while_the_holders_are_under_capacity(int holders, bool granted)
    {
        var others = Enumerable.Range(0, holders).Select(_ => Running()).ToArray();

        var decision = Decide(Settings(WorkflowMode.Parallel, concurrent: 3), [.. others, Waiting(), Queued()]);

        if (granted)
            decision.Should().BeOfType<MachineRunBudgetDecision.Grant>();
        else
            decision.Should().Be(Refused(MachineRunRefusal.Dropped, MachineRunBudget.ConcurrencyLimitReached));
    }

    [Fact]
    public void Parallel_counts_a_parked_sleep_as_a_holder_and_a_parked_trigger_as_none()
    {
        Decide(Settings(WorkflowMode.Parallel, concurrent: 2), Sleeping(), Running()).Should().Be(Refused(MachineRunRefusal.Dropped, MachineRunBudget.ConcurrencyLimitReached));
        Decide(Settings(WorkflowMode.Parallel, concurrent: 2), Waiting(), Rechecking(), Running()).Should().BeOfType<MachineRunBudgetDecision.Grant>();
    }

    [Theory]
    [InlineData(WorkflowOverflowBehavior.Drop, MachineRunRefusal.Dropped)]
    [InlineData(WorkflowOverflowBehavior.Log, MachineRunRefusal.Dropped)]
    [InlineData(WorkflowOverflowBehavior.Error, MachineRunRefusal.Errored)]
    public void Overflow_is_dropped_for_drop_and_log_and_errored_for_error(WorkflowOverflowBehavior overflow, MachineRunRefusal refusal)
    {
        Decide(Settings(WorkflowMode.Parallel, overflow: overflow), Running()).Should().Be(Refused(refusal, MachineRunBudget.ConcurrencyLimitReached));
        Decide(Settings(WorkflowMode.Queued, queued: 0, overflow: overflow), Running()).Should().Be(Refused(refusal, MachineRunBudget.QueueDisabled));
        Decide(Settings(WorkflowMode.Queued, queued: 1, overflow: overflow), Running(), Queued()).Should().Be(Refused(refusal, MachineRunBudget.QueueFull));
    }

    [Fact]
    public void Queued_grants_under_capacity_with_nobody_waiting()
    {
        Decide(Settings(WorkflowMode.Queued, concurrent: 2), Running(), Waiting()).Should().BeOfType<MachineRunBudgetDecision.Grant>();
    }

    [Fact]
    public void Queued_queues_when_the_places_are_taken_and_the_queue_has_room()
    {
        Decide(Settings(WorkflowMode.Queued, concurrent: 1, queued: 2), Running(), Queued()).Should().BeOfType<MachineRunBudgetDecision.Queue>();
    }

    [Fact]
    public void Queued_does_not_jump_a_run_that_is_already_waiting_even_with_a_place_free()
    {
        Decide(Settings(WorkflowMode.Queued, concurrent: 2, queued: 2), Running(), Queued()).Should().BeOfType<MachineRunBudgetDecision.Queue>();
        Decide(Settings(WorkflowMode.Queued, concurrent: 2, queued: 1), Queued()).Should().Be(Refused(MachineRunRefusal.Dropped, MachineRunBudget.QueueFull));
    }

    [Fact]
    public void Queued_with_no_queue_refuses_when_the_places_are_taken_by_name()
    {
        Decide(Settings(WorkflowMode.Queued, concurrent: 1, queued: 0), Sleeping()).Should().Be(Refused(MachineRunRefusal.Dropped, MachineRunBudget.QueueDisabled));
    }

    [Fact]
    public void Queued_counts_only_queued_rows_against_the_queue_bound()
    {
        Decide(Settings(WorkflowMode.Queued, concurrent: 1, queued: 1), Running(), Pending(), Admitted()).Should().BeOfType<MachineRunBudgetDecision.Queue>();
    }

    [Fact]
    public void Capacity_is_one_in_single_and_restart_and_the_setting_in_parallel_and_queued()
    {
        MachineRunBudget.Capacity(Settings(WorkflowMode.Single, concurrent: 5)).Should().Be(1);
        MachineRunBudget.Capacity(Settings(WorkflowMode.Restart, concurrent: 5)).Should().Be(1);
        MachineRunBudget.Capacity(Settings(WorkflowMode.Parallel, concurrent: 5)).Should().Be(5);
        MachineRunBudget.Capacity(Settings(WorkflowMode.Queued, concurrent: 4)).Should().Be(4);
    }

    [Fact]
    public void Promote_grants_the_queued_runs_the_free_places_allow_in_admission_order()
    {
        var first = Row(MachineRunState.Queued, admissionOrder: 10);
        var second = Row(MachineRunState.Queued, admissionOrder: 11);
        var third = Row(MachineRunState.Queued, admissionOrder: 12);

        var decision = MachineRunBudget.Promote(Settings(WorkflowMode.Queued, concurrent: 3), [third, Row(MachineRunState.Running, admissionOrder: 1), second, first]);

        decision.Grant.Should().Equal(first.ExecutionId, second.ExecutionId);
        decision.StandAside.Should().BeEmpty();
    }

    [Fact]
    public void Promote_grants_nothing_when_no_place_is_free()
    {
        var decision = MachineRunBudget.Promote(Settings(WorkflowMode.Queued, concurrent: 2), [Running(), Sleeping(), Queued()]);

        decision.Grant.Should().BeEmpty();
    }

    [Fact]
    public void Promote_does_not_count_a_parked_trigger_as_a_place()
    {
        var queued = Queued();

        MachineRunBudget.Promote(Settings(WorkflowMode.Queued, concurrent: 1), [Waiting(), queued]).Grant.Should().Equal(queued.ExecutionId);
    }

    [Fact]
    public void Promote_in_restart_keeps_only_the_newest_candidate_and_stands_the_rest_aside()
    {
        var oldest = Row(MachineRunState.RestartPending, admissionOrder: 1);
        var middle = Row(MachineRunState.Queued, admissionOrder: 2);
        var newest = Row(MachineRunState.RestartPending, admissionOrder: 3);

        var decision = MachineRunBudget.Promote(Settings(WorkflowMode.Restart), [newest, oldest, middle]);

        decision.Grant.Should().Equal(newest.ExecutionId);
        decision.StandAside.Should().Equal(oldest.ExecutionId, middle.ExecutionId);
    }

    [Fact]
    public void Promote_in_restart_stands_the_older_aside_even_while_a_holder_keeps_the_newest_waiting()
    {
        var oldest = Row(MachineRunState.RestartPending, admissionOrder: 1);
        var newest = Row(MachineRunState.RestartPending, admissionOrder: 2);

        var decision = MachineRunBudget.Promote(Settings(WorkflowMode.Restart), [Running(), oldest, newest]);

        decision.Grant.Should().BeEmpty();
        decision.StandAside.Should().Equal(oldest.ExecutionId);
    }

    [Theory]
    [InlineData(WorkflowMode.Single)]
    [InlineData(WorkflowMode.Restart)]
    public void A_wake_in_single_or_restart_waits_for_a_holder(WorkflowMode mode)
    {
        MachineRunBudget.WakeMayTakeAPlace(Settings(mode), [Running()]).Should().BeFalse();
        MachineRunBudget.WakeMayTakeAPlace(Settings(mode), [Sleeping()]).Should().BeFalse();
        MachineRunBudget.WakeMayTakeAPlace(Settings(mode), [Waiting(), Rechecking()]).Should().BeTrue();
        MachineRunBudget.WakeMayTakeAPlace(Settings(mode), []).Should().BeTrue();
    }

    [Fact]
    public void A_wake_in_single_waits_for_queued_and_restart_pending_runs_but_not_for_an_admitted_one()
    {
        MachineRunBudget.WakeMayTakeAPlace(Settings(WorkflowMode.Single), [Queued()]).Should().BeFalse();
        MachineRunBudget.WakeMayTakeAPlace(Settings(WorkflowMode.Single), [Pending()]).Should().BeFalse();
        MachineRunBudget.WakeMayTakeAPlace(Settings(WorkflowMode.Single), [Admitted()]).Should().BeTrue();
    }

    [Fact]
    public void A_wake_in_restart_waits_for_an_admitted_or_pending_start_but_not_for_a_queued_one()
    {
        MachineRunBudget.WakeMayTakeAPlace(Settings(WorkflowMode.Restart), [Admitted()]).Should().BeFalse();
        MachineRunBudget.WakeMayTakeAPlace(Settings(WorkflowMode.Restart), [Pending()]).Should().BeFalse();
        MachineRunBudget.WakeMayTakeAPlace(Settings(WorkflowMode.Restart), [Queued()]).Should().BeTrue();
    }

    [Theory]
    [InlineData(WorkflowMode.Parallel)]
    [InlineData(WorkflowMode.Queued)]
    public void A_wake_in_parallel_or_queued_takes_a_place_even_over_capacity(WorkflowMode mode)
    {
        MachineRunBudget.WakeMayTakeAPlace(Settings(mode, concurrent: 1), [Running(), Running(), Queued()]).Should().BeTrue();
    }

    [Theory]
    [InlineData(WorkflowMode.Single, true)]
    [InlineData(WorkflowMode.Restart, true)]
    [InlineData(WorkflowMode.Parallel, false)]
    [InlineData(WorkflowMode.Queued, false)]
    public void Only_single_and_restart_wakes_take_the_budget_lock(WorkflowMode mode, bool locks)
    {
        MachineRunBudget.WakeTakesTheBudgetLock(mode).Should().Be(locks);
    }

    [Fact]
    public void A_mode_the_budget_does_not_know_is_refused()
    {
        var unknown = Settings((WorkflowMode)99);

        var decide = () => Decide(unknown);

        decide.Should().Throw<ArgumentOutOfRangeException>();
    }
}
