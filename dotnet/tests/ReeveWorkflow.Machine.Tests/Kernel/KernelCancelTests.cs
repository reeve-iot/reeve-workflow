using AwesomeAssertions;
using ReeveWorkflow.Core.Hosting;
using ReeveWorkflow.Core.Model;
using ReeveWorkflow.Machine.Kernel;
using ReeveWorkflow.Machine.Tests.Core;
using static ReeveWorkflow.Machine.Tests.Kernel.KernelWorlds;

namespace ReeveWorkflow.Machine.Tests.Kernel;

public sealed class KernelCancelTests
{
    [Fact]
    public async Task A_cancel_of_a_run_that_has_not_started_its_first_leaf_ends_it_cancelled()
    {
        using var rig = await KernelRig.GrantedAsync(Chain());
        var kernel = rig.NewKernel();
        await kernel.ActivateAsync(CancellationToken.None);

        kernel.Cancel().Should().Be(MachineRunSignal.Noted);
        var (last, _) = await kernel.SettleAsync();

        last.Should().BeOfType<MachineRunStep.Ended>().Which.Row.Outcome.Should().Be(MachineRunOutcome.Cancelled);
        rig.Leaves!.Runs.Should().Be(0);
        rig.Store.Batches.Last().Ending!.Status.Should().Be(WorkflowExecutionStatus.Cancelled);
    }

    [Fact]
    public async Task A_cancel_of_a_parked_run_starts_a_step_chain_and_ends_it_cancelled()
    {
        using var rig = await KernelRig.GrantedAsync(Trigger());
        var (kernel, _) = await rig.ActiveAsync();

        kernel.Cancel().Should().Be(MachineRunSignal.StartStepping);
        var (last, promoted) = await kernel.SettleAsync();

        last.Should().BeOfType<MachineRunStep.Ended>().Which.Row.Outcome.Should().Be(MachineRunOutcome.Cancelled);
        promoted.Should().BeFalse("the park already gave the place back");
        rig.Scheduler.Wake.Should().BeNull();
        rig.Scheduler.Backstop.Should().BeFalse();
    }

    [Fact]
    public async Task A_cancel_of_a_run_in_a_leaf_reaches_the_leaf_and_ends_the_run_cancelled()
    {
        using var rig = await KernelRig.GrantedAsync(Chain());
        var kernel = rig.NewKernel();
        await kernel.ActivateAsync(CancellationToken.None);
        var reached = new TaskCompletionSource();
        rig.Leaves!.BeforeLeaf = async (_, token) =>
        {
            reached.SetResult();
            await Task.Delay(Timeout.Infinite, token);
        };
        var step = Task.Run(() => kernel.StepAsync(CancellationToken.None));
        await reached.Task;

        kernel.Cancel().Should().Be(MachineRunSignal.Noted);
        (await step).Should().BeOfType<MachineRunStep.Ended>().Which.Row.Outcome.Should().Be(MachineRunOutcome.Cancelled);
        rig.Store.Row(rig.ExecutionId).Outcome.Should().Be(MachineRunOutcome.Cancelled);
        rig.Observer.Events.OfType<NodeFinished>().Should().BeEmpty("the cancelled leaf's result is not applied");
    }

    [Fact]
    public async Task A_cancel_between_attempts_of_a_run_that_never_parked_closes_the_row_as_the_last_attempt_ended()
    {
        var retry = new WorkflowRetryPolicy { MaxAttempts = 2, InitialDelayMs = 600_000 };
        var core = CoreWorld.Chain(["a", "b"]);
        core.State.Throw("b", _ => new InvalidOperationException("boom"));
        using var rig = await KernelRig.GrantedAsync(core.World.WithStart(core.Begin(retry: retry)));
        var (kernel, last) = await rig.ActiveAsync();
        last.Should().BeOfType<MachineRunStep.Idle>();
        rig.Scheduler.Wake!.At.Should().Be(T.AddMilliseconds(600_000));
        rig.Store.ImageOf(rig.ExecutionId).Pending.Should().BeOfType<RunImageRestarting>();

        kernel.Cancel().Should().Be(MachineRunSignal.StartStepping);
        var (ended, _) = await kernel.SettleAsync();

        ended.Should().BeOfType<MachineRunStep.Ended>().Which.Row.Outcome.Should().Be(MachineRunOutcome.Failed);
        var closing = rig.Store.Batches.Last();
        (closing.Ending!.Status, closing.Ending.ErrorMessage).Should().Be((WorkflowExecutionStatus.Failed, "boom"));
    }

    [Fact]
    public async Task A_cancel_that_arrives_twice_or_after_the_end_is_dropped()
    {
        using var rig = await KernelRig.GrantedAsync(Chain());
        var kernel = rig.NewKernel();
        await kernel.ActivateAsync(CancellationToken.None);
        kernel.Cancel();
        kernel.Cancel().Should().Be(MachineRunSignal.Noted);
        await kernel.SettleAsync();

        kernel.Cancel().Should().Be(MachineRunSignal.Dropped);
    }

    [Fact]
    public async Task The_caller_token_of_the_world_cancels_the_run_through_the_loop()
    {
        using var source = new CancellationTokenSource();
        var core = CoreWorld.Chain(["a", "b"], cancellation: source.Token);
        core.State.Behaviours["a"] = _ =>
        {
            source.Cancel();
            return Task.FromResult<IReadOnlyDictionary<string, object?>>(new Dictionary<string, object?> { ["Out"] = "a" });
        };
        using var rig = await KernelRig.GrantedAsync(Of(core));

        var run = await rig.RunToEndAsync();

        run.Row!.Outcome.Should().Be(MachineRunOutcome.Cancelled);
    }

    [Fact]
    public async Task A_debugged_run_pauses_before_a_breakpoint_announces_the_pause_once_and_arms_a_wake_at_the_orphan_check()
    {
        using var rig = await KernelRig.GrantedAsync(Chain());
        var kernel = rig.NewKernel();
        await kernel.ActivateAsync(CancellationToken.None);
        kernel.BeginDebug(["b"], new MachineDebugOptions()).Should().Be(MachineRunSignal.Noted);

        var (first, _) = await kernel.SettleAsync();
        var again = await kernel.StepAsync(CancellationToken.None);

        var held = first.Should().BeOfType<MachineRunStep.Held>().Subject;
        held.Announce.Should().Be(held.Pause);
        held.Pause.Node.NodeId.Should().Be("b");
        again.Should().BeOfType<MachineRunStep.Held>().Which.Announce.Should().BeNull();
        rig.Scheduler.Wake.Should().Be(new MachineWake(held.Pause.WakeAt, false));
        rig.Store.ImageOf(rig.ExecutionId).Pending.Should().BeOfType<RunImageNotPending>("the gate stops before the leaf is started");
    }

    [Fact]
    public async Task A_pause_wake_that_fired_early_is_set_again_when_its_instant_passes_between_the_decision_and_the_arming()
    {
        using var rig = await KernelRig.GrantedAsync(Chain());
        var kernel = rig.NewKernel();
        await kernel.ActivateAsync(CancellationToken.None);
        kernel.BeginDebug(["b"], new MachineDebugOptions());
        var held = (await kernel.SettleAsync()).Last.Should().BeOfType<MachineRunStep.Held>().Subject;
        var calls = rig.Scheduler.WakeCalls;
        var tick = TimeSpan.FromMilliseconds(1);
        rig.World.Clock.SetUtcNow(held.Pause.WakeAt - tick);
        rig.World.Clock.AutoAdvanceAmount = tick;
        kernel.Wake().Should().Be(MachineRunSignal.StartStepping);

        (await kernel.StepAsync(CancellationToken.None)).Should().BeOfType<MachineRunStep.Held>();

        rig.Scheduler.WakeCalls.Should().Be(calls + 1);
        rig.Scheduler.Due.Should().Be(held.Pause.WakeAt);
    }

    [Fact]
    public async Task Resuming_a_paused_run_lets_it_run_to_the_end_and_a_command_that_fits_no_state_is_refused()
    {
        using var rig = await KernelRig.GrantedAsync(Chain());
        var kernel = rig.NewKernel();
        kernel.Command(MachineDebugCommand.Resume).Should().Be((new MachineDebugCommandResult.WrongState(MachineDebugStatus.Ended), MachineRunSignal.Dropped), "the kernel is not active");
        await kernel.ActivateAsync(CancellationToken.None);
        kernel.Command(MachineDebugCommand.Resume).Signal.Should().Be(MachineRunSignal.Dropped, "the run is not debugged");
        kernel.BeginDebug(["b"], new MachineDebugOptions());
        await kernel.SettleAsync();

        var (result, signal) = kernel.Command(MachineDebugCommand.Resume);
        var (last, _) = await kernel.SettleAsync();

        result.Should().BeOfType<MachineDebugCommandResult.Applied>();
        signal.Should().Be(MachineRunSignal.StartStepping);
        last.Should().BeOfType<MachineRunStep.Ended>().Which.Row.Outcome.Should().Be(MachineRunOutcome.Completed);
    }

    [Fact]
    public async Task Stepping_a_paused_run_pauses_it_again_at_the_next_node()
    {
        using var rig = await KernelRig.GrantedAsync(Chain());
        var kernel = rig.NewKernel();
        await kernel.ActivateAsync(CancellationToken.None);
        kernel.BeginDebug(["b"], new MachineDebugOptions());
        await kernel.SettleAsync();

        kernel.Command(MachineDebugCommand.Step).Signal.Should().Be(MachineRunSignal.StartStepping);
        var (last, _) = await kernel.SettleAsync();

        var held = last.Should().BeOfType<MachineRunStep.Held>().Subject;
        held.Announce.Should().Be(held.Pause);
        held.Pause.Node.NodeId.Should().Be("c");
    }

    [Fact]
    public async Task Killing_a_paused_run_cancels_it()
    {
        using var rig = await KernelRig.GrantedAsync(Chain());
        var kernel = rig.NewKernel();
        await kernel.ActivateAsync(CancellationToken.None);
        kernel.BeginDebug(["b"], new MachineDebugOptions());
        await kernel.SettleAsync();

        var (result, signal) = kernel.Command(MachineDebugCommand.Kill);
        var (last, _) = await kernel.SettleAsync();

        result.Should().BeOfType<MachineDebugCommandResult.CancelRun>();
        signal.Should().Be(MachineRunSignal.StartStepping);
        last.Should().BeOfType<MachineRunStep.Ended>().Which.Row.Outcome.Should().Be(MachineRunOutcome.Cancelled);
    }

    [Fact]
    public async Task A_pause_nobody_answers_for_the_orphan_timeout_is_abandoned_and_the_run_is_cancelled()
    {
        using var rig = await KernelRig.GrantedAsync(Chain());
        var kernel = rig.NewKernel();
        await kernel.ActivateAsync(CancellationToken.None);
        kernel.BeginDebug(["b"], new MachineDebugOptions { OrphanTimeout = TimeSpan.FromSeconds(60) });
        var (first, _) = await kernel.SettleAsync();
        var pause = ((MachineRunStep.Held)first).Pause;

        rig.World.Clock.SetUtcNow(pause.OrphanDeadline);
        rig.Scheduler.Fired();
        kernel.Wake().Should().Be(MachineRunSignal.StartStepping);
        var (last, _) = await kernel.SettleAsync();

        last.Should().BeOfType<MachineRunStep.Ended>().Which.Row.Outcome.Should().Be(MachineRunOutcome.Cancelled);
    }

    [Fact]
    public async Task A_cancel_of_an_abandoned_pause_whose_commit_fails_is_applied_by_the_next_step_and_the_held_leaf_never_runs()
    {
        using var rig = await KernelRig.GrantedAsync(Chain());
        var kernel = rig.NewKernel();
        await kernel.ActivateAsync(CancellationToken.None);
        kernel.BeginDebug(["b"], new MachineDebugOptions { OrphanTimeout = TimeSpan.FromSeconds(60) });
        var (first, _) = await kernel.SettleAsync();
        var ran = rig.Leaves!.Runs;
        var failures = 1;
        rig.Store.BeforeCommit = _ => failures-- > 0 ? throw new KernelCrash() : Task.CompletedTask;
        rig.World.Clock.SetUtcNow(((MachineRunStep.Held)first).Pause.OrphanDeadline);
        rig.Scheduler.Fired();
        kernel.Wake().Should().Be(MachineRunSignal.StartStepping);

        await kernel.Invoking(k => k.SettleAsync()).Should().ThrowAsync<KernelCrash>();
        var (last, _) = await kernel.SettleAsync();

        last.Should().BeOfType<MachineRunStep.Ended>().Which.Row.Outcome.Should().Be(MachineRunOutcome.Cancelled);
        rig.Leaves.Runs.Should().Be(ran);
    }

    [Fact]
    public async Task Breakpoints_set_while_a_leaf_runs_take_effect_at_the_next_decision()
    {
        using var rig = await KernelRig.GrantedAsync(Chain());
        var kernel = rig.NewKernel();
        await kernel.ActivateAsync(CancellationToken.None);
        kernel.BeginDebug([], new MachineDebugOptions());
        var gate = new TaskCompletionSource();
        var reached = new TaskCompletionSource();
        rig.Leaves!.BeforeLeaf = async (invoke, _) =>
        {
            if (invoke.Node.NodeId != "a")
                return;
            reached.SetResult();
            await gate.Task;
        };
        var step = Task.Run(() => kernel.SettleAsync());
        await reached.Task;

        kernel.SetBreakpoints(["c"]).Should().Be(MachineRunSignal.Noted);
        gate.SetResult();
        var (last, _) = await step;

        last.Should().BeOfType<MachineRunStep.Held>().Which.Pause.Node.NodeId.Should().Be("c");
    }

    [Fact]
    public async Task Breakpoints_of_a_run_that_is_not_debugged_are_dropped()
    {
        using var rig = await KernelRig.GrantedAsync(Chain());
        var kernel = rig.NewKernel();
        await kernel.ActivateAsync(CancellationToken.None);

        kernel.SetBreakpoints(["b"]).Should().Be(MachineRunSignal.Dropped);
    }

    [Fact]
    public async Task A_kill_that_arrives_while_the_leaf_started_commit_is_in_flight_runs_no_leaf_and_ends_the_run_cancelled()
    {
        using var rig = await KernelRig.GrantedAsync(Chain());
        var kernel = rig.NewKernel();
        await kernel.ActivateAsync(CancellationToken.None);
        kernel.BeginDebug([], new MachineDebugOptions());
        var reached = new TaskCompletionSource();
        var release = new TaskCompletionSource();
        rig.Store.BeforeCommit = async _ =>
        {
            rig.Store.BeforeCommit = null;
            reached.SetResult();
            await release.Task;
        };
        var step = Task.Run(() => kernel.StepAsync(CancellationToken.None));
        await reached.Task;

        var (result, signal) = kernel.Command(MachineDebugCommand.Kill);
        release.SetResult();

        result.Should().BeOfType<MachineDebugCommandResult.CancelRun>();
        signal.Should().Be(MachineRunSignal.Noted);
        (await step).Should().BeOfType<MachineRunStep.Continue>();
        rig.Leaves!.Runs.Should().Be(0, "the leaf was started in the store but never run");
        var (last, _) = await kernel.SettleAsync();
        last.Should().BeOfType<MachineRunStep.Ended>().Which.Row.Outcome.Should().Be(MachineRunOutcome.Cancelled);
        rig.Leaves.Runs.Should().Be(0);
    }

    [Fact]
    public async Task A_pause_wake_that_fires_after_the_pause_was_released_runs_nothing_twice()
    {
        using var rig = await KernelRig.GrantedAsync(Chain());
        var kernel = rig.NewKernel();
        await kernel.ActivateAsync(CancellationToken.None);
        kernel.BeginDebug(["b"], new MachineDebugOptions());
        await kernel.SettleAsync();
        var gate = new TaskCompletionSource();
        var reached = new TaskCompletionSource();
        rig.Leaves!.BeforeLeaf = async (invoke, _) =>
        {
            if (invoke.Node.NodeId != "b")
                return;
            reached.SetResult();
            await gate.Task;
        };
        kernel.Command(MachineDebugCommand.Resume).Signal.Should().Be(MachineRunSignal.StartStepping);
        var step = Task.Run(() => kernel.SettleAsync());
        await reached.Task;

        rig.Scheduler.Fired();
        kernel.Wake().Should().Be(MachineRunSignal.Noted);
        gate.SetResult();
        var (last, _) = await step;

        last.Should().BeOfType<MachineRunStep.Ended>().Which.Row.Outcome.Should().Be(MachineRunOutcome.Completed);
        rig.Journal.Count(entry => entry == "leaf:b").Should().Be(1);
        rig.Journal.Count(entry => entry == "leaf:c").Should().Be(1);
    }

    [Fact]
    public async Task A_breakpoint_set_while_a_block_is_unavailable_holds_the_node_when_the_retry_comes()
    {
        using var rig = await KernelRig.GrantedAsync(Chain());
        var unavailable = true;
        rig.Eligibility.Answer = _ => unavailable ? new MachineEligibility.BlockUnavailable() : new MachineEligibility.Eligible();
        var kernel = rig.NewKernel();
        await kernel.ActivateAsync(CancellationToken.None);
        kernel.BeginDebug([], new MachineDebugOptions());
        (await kernel.SettleAsync()).Last.Should().BeOfType<MachineRunStep.Idle>();

        kernel.SetBreakpoints(["a"]);
        unavailable = false;
        rig.World.Clock.SetUtcNow(rig.Scheduler.Due!.Value);
        rig.Scheduler.Fired();
        kernel.Wake();
        var (last, _) = await kernel.SettleAsync();

        last.Should().BeOfType<MachineRunStep.Held>().Which.Pause.Node.NodeId.Should().Be("a");
        rig.Leaves!.Runs.Should().Be(0);
    }

    [Fact]
    public async Task A_signal_during_the_step_that_would_hold_the_run_makes_it_continue_first_and_the_pause_is_still_announced_by_the_held_step_that_follows()
    {
        using var rig = await KernelRig.GrantedAsync(Chain());
        var kernel = rig.NewKernel();
        await kernel.ActivateAsync(CancellationToken.None);
        kernel.BeginDebug(["b", "c"], new MachineDebugOptions());
        var results = new List<MachineRunStep>();
        var signalledDuring = -1;
        rig.Scheduler.OnSetWake = wake =>
        {
            if (wake is null || signalledDuring >= 0)
                return;
            signalledDuring = results.Count;
            kernel.Wake().Should().Be(MachineRunSignal.Noted);
        };
        MachineRunStep step;
        do
        {
            step = await kernel.StepAsync(CancellationToken.None);
            results.Add(step);
        }
        while (step is MachineRunStep.Continue);

        signalledDuring.Should().BeGreaterThan(0);
        results[signalledDuring].Should().BeOfType<MachineRunStep.Continue>("a signal arrived while the step that would hold the run was running");
        results.Should().HaveCount(signalledDuring + 2);
        results[signalledDuring].Announce!.Node.NodeId.Should().Be("b", "the Continue that swallowed the Held carries the pause");
        results.Last().Should().BeOfType<MachineRunStep.Held>().Which.Announce.Should().BeNull("the pause was announced already");

        kernel.Command(MachineDebugCommand.Resume).Result.Should().BeOfType<MachineDebugCommandResult.Applied>();
        kernel.Command(MachineDebugCommand.Resume).Result.Should().BeOfType<MachineDebugCommandResult.WrongState>("a second resume finds the run running");
        var (second, _) = await kernel.SettleAsync();

        second.Should().BeOfType<MachineRunStep.Held>().Which.Announce!.Node.NodeId.Should().Be("c");
        results.Add(second);
        results.Select(result => result.Announce).OfType<MachineDebugPause>().Select(pause => pause.Node.NodeId).Should().Equal("b", "c");
    }

    [Fact]
    public async Task A_node_released_by_a_resume_runs_after_a_block_that_was_unavailable_comes_back_without_a_second_pause()
    {
        using var rig = await KernelRig.GrantedAsync(Chain());
        var kernel = rig.NewKernel();
        await kernel.ActivateAsync(CancellationToken.None);
        kernel.BeginDebug(["b"], new MachineDebugOptions());
        (await kernel.SettleAsync()).Last.Should().BeOfType<MachineRunStep.Held>();
        rig.Eligibility.Answer = _ => new MachineEligibility.BlockUnavailable();
        kernel.Command(MachineDebugCommand.Resume).Signal.Should().Be(MachineRunSignal.StartStepping);

        (await kernel.SettleAsync()).Last.Should().BeOfType<MachineRunStep.Idle>();
        rig.Eligibility.Answer = _ => new MachineEligibility.Eligible();
        rig.World.Clock.SetUtcNow(rig.Scheduler.Due!.Value);
        rig.Scheduler.Fired();
        kernel.Wake();
        var (last, _) = await kernel.SettleAsync();

        last.Should().BeOfType<MachineRunStep.Ended>().Which.Row.Outcome.Should().Be(MachineRunOutcome.Completed);
        rig.Journal.Count(entry => entry == "leaf:b").Should().Be(1);
    }

    [Fact]
    public async Task A_node_released_by_a_step_runs_after_a_block_that_was_unavailable_comes_back_and_the_run_pauses_at_the_next_node()
    {
        using var rig = await KernelRig.GrantedAsync(Chain());
        var kernel = rig.NewKernel();
        await kernel.ActivateAsync(CancellationToken.None);
        kernel.BeginDebug(["b"], new MachineDebugOptions());
        (await kernel.SettleAsync()).Last.Should().BeOfType<MachineRunStep.Held>();
        rig.Eligibility.Answer = _ => new MachineEligibility.BlockUnavailable();
        kernel.Command(MachineDebugCommand.Step).Signal.Should().Be(MachineRunSignal.StartStepping);

        (await kernel.SettleAsync()).Last.Should().BeOfType<MachineRunStep.Idle>();
        rig.Eligibility.Answer = _ => new MachineEligibility.Eligible();
        rig.World.Clock.SetUtcNow(rig.Scheduler.Due!.Value);
        rig.Scheduler.Fired();
        kernel.Wake();
        var (last, _) = await kernel.SettleAsync();

        last.Should().BeOfType<MachineRunStep.Held>().Which.Pause.Node.NodeId.Should().Be("c");
        rig.Journal.Count(entry => entry == "leaf:b").Should().Be(1);
    }
}
