using AwesomeAssertions;
using ReeveWorkflow.Core.Hosting;
using ReeveWorkflow.Machine.Kernel;
using static ReeveWorkflow.Machine.Tests.Kernel.KernelWorlds;

namespace ReeveWorkflow.Machine.Tests.Kernel;

public sealed class KernelProtocolTests
{
    [Fact]
    public async Task A_trigger_wait_parks_the_run_with_a_durable_wake_armed_before_the_commit_and_no_backstop()
    {
        using var rig = await KernelRig.GrantedAsync(Trigger(TimeSpan.FromMinutes(10)));

        var (kernel, last) = await rig.ActiveAsync();

        last.Should().BeOfType<MachineRunStep.Idle>();
        var row = rig.Store.Row(rig.ExecutionId);
        (row.State, row.ParkedKind, row.WaitSequence).Should().Be((MachineRunState.Parked, MachineRunParkedKind.Trigger, 1L));
        rig.Journal.IndexOf("wake:10:40:00:durable").Should().BeLessThan(rig.Journal.IndexOf("commit:Parked"));
        rig.Scheduler.Backstop.Should().BeFalse();
        rig.Scheduler.Wake.Should().Be(new MachineWake(T.AddMinutes(10), true));
        rig.Observer.Commits.Last().PlaceReleased.Should().BeTrue();
        rig.Leaves!.Released.Should().Be(1);
        kernel.Wake().Should().Be(MachineRunSignal.StartStepping);
    }

    [Fact]
    public async Task A_sleep_keeps_the_backstop_and_a_volatile_wake_and_keeps_its_place_until_the_run_ends()
    {
        using var rig = await KernelRig.GrantedAsync(Sleep(60_000));

        var (_, last) = await rig.ActiveAsync();

        last.Should().BeOfType<MachineRunStep.Idle>();
        rig.Store.Row(rig.ExecutionId).ParkedKind.Should().Be(MachineRunParkedKind.Sleep);
        rig.Scheduler.Backstop.Should().BeTrue();
        rig.Scheduler.Wake.Should().Be(new MachineWake(T.AddSeconds(60), false));
        rig.Observer.Commits.Should().NotContain(commit => commit.PlaceReleased);
    }

    [Fact]
    public async Task A_sleep_run_that_is_driven_on_gives_its_place_back_when_it_ends_and_says_so_in_the_step()
    {
        using var rig = await KernelRig.GrantedAsync(Sleep(60_000));
        var (kernel, _) = await rig.ActiveAsync();
        rig.World.Clock.SetUtcNow(T.AddSeconds(60));
        rig.Scheduler.Fired();
        kernel.Wake().Should().Be(MachineRunSignal.StartStepping);

        var (last, promoted) = await kernel.SettleAsync();

        last.Should().BeOfType<MachineRunStep.Ended>().Which.Row.Outcome.Should().Be(MachineRunOutcome.Completed);
        promoted.Should().BeTrue();
        last.PromoteWorkflow.Should().BeTrue();
        rig.Scheduler.Backstop.Should().BeFalse();
        rig.Scheduler.Wake.Should().BeNull();
        rig.Leaves!.Released.Should().BeGreaterThan(0);
    }

    [Fact]
    public async Task A_recheck_wait_keeps_a_volatile_wake_at_its_interval_and_a_backstop_and_gives_its_place_back()
    {
        using var rig = await KernelRig.GrantedAsync(Recheck(TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(35)));

        var (_, last) = await rig.ActiveAsync();

        last.Should().BeOfType<MachineRunStep.Idle>();
        rig.Store.Row(rig.ExecutionId).ParkedKind.Should().Be(MachineRunParkedKind.Recheck);
        rig.Scheduler.Backstop.Should().BeTrue();
        rig.Scheduler.Wake!.Durable.Should().BeFalse();
        rig.Observer.Commits.Count(commit => commit.PlaceReleased).Should().Be(1, "only the first park gives the place back");
    }

    [Fact]
    public async Task A_delivery_for_an_older_park_a_key_the_wait_does_not_name_or_a_run_that_is_not_parked_is_dropped()
    {
        using var rig = await KernelRig.GrantedAsync(Trigger());
        var running = rig.NewKernel();
        await running.ActivateAsync(CancellationToken.None);
        running.Deliver(rig.Delivery(sequence: 0)).Should().Be(MachineRunSignal.Dropped, "the run is running");
        await running.SettleAsync();

        var parked = rig.Store.Row(rig.ExecutionId);
        var kernel = rig.NewKernel();
        await kernel.ActivateAsync(CancellationToken.None);

        kernel.Deliver(rig.Delivery(sequence: parked.WaitSequence - 1)).Should().Be(MachineRunSignal.Dropped);
        kernel.Deliver(rig.Delivery(key: "another")).Should().Be(MachineRunSignal.Dropped, "the wait names no such key, so the leaf host would refuse it and wedge the queue");
        kernel.Deliver(rig.Delivery()).Should().Be(MachineRunSignal.StartStepping);
    }

    [Fact]
    public async Task A_delivery_for_a_park_the_store_committed_and_the_kernel_has_not_remembered_yet_is_queued_and_applied()
    {
        using var rig = await KernelRig.GrantedAsync(Trigger());
        var kernel = rig.NewKernel();
        var signals = new List<MachineRunSignal>();
        rig.Leaves!.BeforeLeaf = (invoke, _) =>
        {
            if (invoke.Node.ToString() == "w")
                signals.Add(kernel.Deliver(rig.Delivery(sequence: 1)));
            return Task.CompletedTask;
        };
        await kernel.ActivateAsync(CancellationToken.None);

        var (last, _) = await kernel.SettleAsync();

        signals.Should().Equal(MachineRunSignal.Noted);
        last.Should().BeOfType<MachineRunStep.Ended>();
        rig.Journal.Count(entry => entry == "deliver:k").Should().Be(1);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_delivery_for_a_park_whose_commit_answer_was_lost_loses_the_run_and_the_next_activation_applies_it(bool arrivesDuringTheStep)
    {
        using var rig = await KernelRig.GrantedAsync(Trigger());
        var kernel = rig.NewKernel();
        await kernel.ActivateAsync(CancellationToken.None);
        var parked = rig.Store.Row(rig.ExecutionId).WaitSequence + 1;
        var delivery = rig.Delivery(sequence: parked);
        rig.Store.BeforeCommit = commit =>
        {
            if (arrivesDuringTheStep && commit.Target is MachineRunTarget.Parked)
                kernel.Deliver(delivery).Should().Be(MachineRunSignal.Noted);
            return Task.CompletedTask;
        };
        rig.Store.LostAnswer = commit => commit.Target is MachineRunTarget.Parked ? new KernelCrash() : null;
        await kernel.Invoking(k => k.SettleAsync()).Should().ThrowAsync<KernelCrash>();
        rig.Store.BeforeCommit = null;
        rig.Store.LostAnswer = null;
        if (arrivesDuringTheStep)
            kernel.Wake().Should().Be(MachineRunSignal.StartStepping);
        else
            kernel.Deliver(delivery).Should().Be(MachineRunSignal.StartStepping);

        var (last, _) = await kernel.SettleAsync();

        var lost = last.Should().BeOfType<MachineRunStep.Lost>().Which;
        lost.Current.Should().Be(rig.Store.Row(rig.ExecutionId));
        lost.Undelivered.Should().Equal(delivery);
        var next = rig.NewKernel();
        await next.ActivateAsync(CancellationToken.None);
        next.Deliver(lost.Undelivered[0]).Should().Be(MachineRunSignal.StartStepping);
        (await next.SettleAsync()).Last.Should().BeOfType<MachineRunStep.Ended>().Which.Row.Outcome.Should().Be(MachineRunOutcome.Completed);
    }

    [Fact]
    public async Task A_second_delivery_of_the_same_park_is_noted_while_stepping_and_dropped_once_the_first_woke_the_run()
    {
        using var rig = await KernelRig.GrantedAsync(Trigger());
        var (kernel, _) = await rig.ActiveAsync();

        kernel.Deliver(rig.Delivery()).Should().Be(MachineRunSignal.StartStepping);
        kernel.Deliver(rig.Delivery()).Should().Be(MachineRunSignal.Noted);
        var (last, _) = await kernel.SettleAsync();

        last.Should().BeOfType<MachineRunStep.Ended>();
        rig.Journal.Count(entry => entry == "deliver:k").Should().Be(1);
        kernel.Deliver(rig.Delivery(sequence: 1)).Should().Be(MachineRunSignal.Dropped, "the kernel closed with the run");
    }

    [Fact]
    public async Task Deliveries_of_a_predicate_wait_are_evaluated_in_arrival_order_and_a_refused_one_leaves_the_run_parked()
    {
        using var rig = await KernelRig.GrantedAsync(Predicate());
        var (kernel, _) = await rig.ActiveAsync();
        var commitsWhenParked = rig.Store.Commits.Count;

        kernel.Deliver(rig.Delivery(variables: new Dictionary<string, object?> { ["value"] = 3L })).Should().Be(MachineRunSignal.StartStepping);
        kernel.Deliver(rig.Delivery(variables: new Dictionary<string, object?> { ["value"] = 9L })).Should().Be(MachineRunSignal.Noted);
        var (last, _) = await kernel.SettleAsync();

        last.Should().BeOfType<MachineRunStep.Ended>();
        rig.Journal.Count(entry => entry == "deliver:k").Should().Be(2);
        rig.Store.Commits.Skip(commitsWhenParked).First().Target.Should().BeOfType<MachineRunTarget.Running>("the first delivery was refused and committed nothing");
    }

    [Fact]
    public async Task A_wake_commit_that_finds_the_place_taken_leaves_the_run_parked_and_arms_a_retry_and_the_delivery_is_evaluated_again()
    {
        using var rig = await KernelRig.GrantedAsync(Trigger());
        var (kernel, _) = await rig.ActiveAsync();
        var refuse = true;
        rig.Store.Script = commit => refuse && commit.Target is MachineRunTarget.Running ? new MachineRunCommitResult.PlaceTaken(rig.Store.Row(rig.ExecutionId)) : null;
        kernel.Deliver(rig.Delivery());

        var (first, _) = await kernel.SettleAsync();

        first.Should().BeOfType<MachineRunStep.Idle>();
        rig.Store.Row(rig.ExecutionId).State.Should().Be(MachineRunState.Parked);
        rig.Scheduler.Wake.Should().Be(new MachineWake(T.AddMinutes(1), true));
        refuse = false;
        rig.World.Clock.SetUtcNow(T.AddMinutes(1));
        rig.Scheduler.Fired();
        kernel.Wake().Should().Be(MachineRunSignal.StartStepping);

        var (second, _) = await kernel.SettleAsync();

        second.Should().BeOfType<MachineRunStep.Ended>();
        rig.Journal.Count(entry => entry == "deliver:k").Should().Be(2);
    }

    [Fact]
    public async Task A_commit_that_another_writer_got_in_front_of_loses_the_run_and_closes_the_kernel()
    {
        using var rig = await KernelRig.GrantedAsync(Trigger());
        var (kernel, _) = await rig.ActiveAsync();
        rig.Store.Replace(rig.ExecutionId, row => row with { Revision = row.Revision + 1 });
        kernel.Deliver(rig.Delivery());

        var (last, _) = await kernel.SettleAsync();

        last.Should().BeOfType<MachineRunStep.Lost>().Which.Current!.Revision.Should().Be(rig.Store.Row(rig.ExecutionId).Revision);
        kernel.Wake().Should().Be(MachineRunSignal.Dropped);
        kernel.Cancel().Should().Be(MachineRunSignal.Dropped);
        await ((Func<Task>)(() => kernel.StepAsync(CancellationToken.None))).Should().ThrowAsync<InvalidOperationException>();
    }

    [Fact]
    public async Task A_commit_for_a_row_that_is_gone_loses_the_run_with_no_current_row()
    {
        using var rig = await KernelRig.GrantedAsync(Chain());
        var kernel = rig.NewKernel();
        await kernel.ActivateAsync(CancellationToken.None);
        rig.Store.Script = _ => new MachineRunCommitResult.Missing();

        var step = await kernel.StepAsync(CancellationToken.None);

        step.Should().BeOfType<MachineRunStep.Lost>().Which.Current.Should().BeNull();
    }

    [Fact]
    public async Task A_second_step_while_one_runs_is_refused_and_the_first_goes_on()
    {
        using var rig = await KernelRig.GrantedAsync(Chain());
        var kernel = rig.NewKernel();
        var gate = new TaskCompletionSource();
        var reached = new TaskCompletionSource();
        rig.Leaves!.BeforeLeaf = async (_, _) =>
        {
            reached.SetResult();
            await gate.Task;
        };
        await kernel.ActivateAsync(CancellationToken.None);
        var first = Task.Run(() => kernel.StepAsync(CancellationToken.None));
        await reached.Task;

        var second = () => kernel.StepAsync(CancellationToken.None);

        await second.Should().ThrowAsync<InvalidOperationException>();
        gate.SetResult();
        (await first).Should().BeOfType<MachineRunStep.Continue>();
    }

    [Fact]
    public async Task A_signal_that_arrives_during_the_step_that_would_end_the_chain_makes_it_answer_continue()
    {
        using var rig = await KernelRig.GrantedAsync(Trigger());
        var (kernel, _) = await rig.ActiveAsync();
        var gate = new TaskCompletionSource();
        var reached = new TaskCompletionSource();
        rig.Leaves!.BeforeDeliver = async (_, _) =>
        {
            reached.SetResult();
            await gate.Task;
        };
        kernel.Deliver(rig.Delivery()).Should().Be(MachineRunSignal.StartStepping);
        var step = Task.Run(() => kernel.StepAsync(CancellationToken.None));
        await reached.Task;

        kernel.Wake().Should().Be(MachineRunSignal.Noted);
        gate.SetResult();

        (await step).Should().BeOfType<MachineRunStep.Continue>();
    }

    [Fact]
    public async Task Activating_a_finished_or_a_missing_run_or_one_that_holds_no_place_says_so_and_disarms_what_an_earlier_activation_armed()
    {
        static async Task<KernelRig> ArmedAsync()
        {
            var rig = await KernelRig.GrantedAsync(Sleep(60_000));
            await rig.ActiveAsync();
            rig.Scheduler.Backstop.Should().BeTrue();
            rig.Scheduler.Wake.Should().NotBeNull();
            return rig;
        }

        using var finished = await ArmedAsync();
        finished.Store.Replace(finished.ExecutionId, row => row with { State = MachineRunState.Finished });
        using var admitted = await ArmedAsync();
        admitted.Store.Replace(admitted.ExecutionId, row => row with { State = MachineRunState.Admitted });
        using var missing = await ArmedAsync();

        (await finished.NewKernel().ActivateAsync(CancellationToken.None)).Should().BeOfType<MachineRunActivation.Ended>();
        (await admitted.NewKernel().ActivateAsync(CancellationToken.None)).Should().BeOfType<MachineRunActivation.NotGranted>();
        using var unknown = new MachineRunKernel(Guid.NewGuid(), missing.NewKernelServices());
        (await unknown.ActivateAsync(CancellationToken.None)).Should().BeOfType<MachineRunActivation.Missing>();

        foreach (var rig in new[] { finished, admitted, missing })
        {
            rig.Scheduler.Backstop.Should().BeFalse();
            rig.Scheduler.Wake.Should().BeNull();
        }
    }

    [Fact]
    public async Task A_disposed_kernel_drops_every_signal_and_refuses_to_step_or_activate()
    {
        using var rig = await KernelRig.GrantedAsync(Trigger());
        var (kernel, _) = await rig.ActiveAsync();
        kernel.BeginDebug([], new MachineDebugOptions()).Should().Be(MachineRunSignal.Noted);

        kernel.Dispose();
        kernel.Dispose();

        kernel.Wake().Should().Be(MachineRunSignal.Dropped);
        kernel.Deliver(rig.Delivery()).Should().Be(MachineRunSignal.Dropped);
        kernel.Cancel().Should().Be(MachineRunSignal.Dropped);
        kernel.BeginDebug([], new MachineDebugOptions()).Should().Be(MachineRunSignal.Dropped);
        kernel.SetBreakpoints([]).Should().Be(MachineRunSignal.Dropped);
        var command = kernel.Command(MachineDebugCommand.Kill);
        command.Result.Should().BeOfType<MachineDebugCommandResult.WrongState>();
        command.Signal.Should().Be(MachineRunSignal.Dropped);
        await kernel.Invoking(k => k.StepAsync(CancellationToken.None)).Should().ThrowAsync<ObjectDisposedException>();
        await kernel.Invoking(k => k.ActivateAsync(CancellationToken.None)).Should().ThrowAsync<ObjectDisposedException>();
    }

    [Fact]
    public async Task A_kernel_is_activated_once()
    {
        using var rig = await KernelRig.GrantedAsync(Chain());
        var kernel = rig.NewKernel();
        await kernel.ActivateAsync(CancellationToken.None);

        var again = () => kernel.ActivateAsync(CancellationToken.None);

        await again.Should().ThrowAsync<InvalidOperationException>();
    }

    [Fact]
    public async Task The_activation_of_a_parked_run_arms_the_schedule_the_stored_state_needs()
    {
        using var rig = await KernelRig.GrantedAsync(Trigger(TimeSpan.FromMinutes(10)));
        await rig.ActiveAsync();
        rig.Scheduler.Fired();

        var activation = await rig.NewKernel().ActivateAsync(CancellationToken.None);

        activation.Should().BeOfType<MachineRunActivation.Idle>();
        rig.Scheduler.Wake.Should().Be(new MachineWake(T.AddMinutes(10), true));
        rig.Scheduler.Backstop.Should().BeFalse();
    }


    [Fact]
    public async Task A_trigger_wait_whose_timeout_is_due_at_the_activation_keeps_a_durable_wake_through_the_first_step()
    {
        using var rig = await KernelRig.GrantedAsync(Trigger(TimeSpan.FromMinutes(10)));
        await rig.ActiveAsync();
        rig.World.Clock.SetUtcNow(T.AddMinutes(15));
        var kernel = rig.NewKernel();

        var activation = await kernel.ActivateAsync(CancellationToken.None);

        activation.Should().BeOfType<MachineRunActivation.Step>();
        rig.Scheduler.Wake.Should().Be(new MachineWake(T.AddMinutes(15), true));
    }

    [Fact]
    public async Task A_delivery_that_waited_in_the_queue_past_the_timeout_does_not_wedge_the_run_and_the_timeout_is_applied()
    {
        using var rig = await KernelRig.GrantedAsync(Trigger(TimeSpan.FromMinutes(10)));
        var (kernel, _) = await rig.ActiveAsync();
        kernel.Deliver(rig.Delivery()).Should().Be(MachineRunSignal.StartStepping);
        rig.World.Clock.SetUtcNow(T.AddMinutes(10));

        var (last, _) = await kernel.SettleAsync();

        last.Should().BeOfType<MachineRunStep.Ended>();
        rig.Journal.Should().NotContain("deliver:k");
        rig.Journal.Should().Contain(entry => entry.StartsWith("resume:"));
    }
}
