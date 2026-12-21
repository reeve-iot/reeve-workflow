using AwesomeAssertions;
using ReeveWorkflow.Core.Execution;
using ReeveWorkflow.Core.Hosting;
using ReeveWorkflow.Core.Model;
using ReeveWorkflow.Machine.Kernel;
using ReeveWorkflow.Machine.Tests.Core;
using static ReeveWorkflow.Machine.Tests.Kernel.KernelWorlds;

namespace ReeveWorkflow.Machine.Tests.Kernel;

public sealed class KernelFailureTests
{
    private static MachineStepException LookupFailed() => new(MachineRules.WakeLookupFailed, "the lookup failed");

    private static void AdvanceToTheWake(KernelRig rig, MachineRunKernel kernel)
    {
        var due = rig.Scheduler.Wake!.At;
        if (due > rig.World.Clock.GetUtcNow())
            rig.World.Clock.SetUtcNow(due);
        rig.Scheduler.Fired();
        kernel.Wake().Should().Be(MachineRunSignal.StartStepping);
    }

    [Fact]
    public async Task A_wake_that_is_due_and_cannot_look_up_what_it_needs_applies_nothing_and_is_retried_without_a_limit()
    {
        var rig = await KernelRig.GrantedAsync(Trigger(TimeSpan.FromSeconds(60)));
        var (kernel, _) = await rig.ActiveAsync();
        var failures = 8;
        rig.Leaves!.BeforeResume = (_, _) => failures-- > 0 ? throw LookupFailed() : Task.CompletedTask;
        var revision = rig.Store.Row(rig.ExecutionId).Revision;

        for (var attempt = 0; attempt < 8; attempt++)
        {
            AdvanceToTheWake(rig, kernel);
            var (last, _) = await kernel.SettleAsync();
            last.Should().BeOfType<MachineRunStep.Idle>();
            rig.Scheduler.Wake!.At.Should().Be(rig.World.Clock.GetUtcNow() + TimeSpan.FromMinutes(1));
            rig.Store.Row(rig.ExecutionId).Revision.Should().Be(revision, "nothing was applied or committed");
        }

        AdvanceToTheWake(rig, kernel);
        (await kernel.SettleAsync()).Last.Should().BeOfType<MachineRunStep.Ended>().Which.Row.Outcome.Should().Be(MachineRunOutcome.Completed);
    }

    [Fact]
    public async Task A_delivery_that_cannot_look_up_what_it_needs_stays_queued_and_is_retried_at_each_tick_until_it_succeeds()
    {
        var rig = await KernelRig.GrantedAsync(Trigger());
        var (kernel, _) = await rig.ActiveAsync();
        var failures = 3;
        rig.Leaves!.BeforeDeliver = (_, _) => failures-- > 0 ? throw LookupFailed() : Task.CompletedTask;
        kernel.Deliver(rig.Delivery());

        for (var attempt = 0; attempt < 3; attempt++)
        {
            var (last, _) = await kernel.SettleAsync();
            last.Should().BeOfType<MachineRunStep.Idle>();
            rig.Store.Row(rig.ExecutionId).State.Should().Be(MachineRunState.Parked);
            AdvanceToTheWake(rig, kernel);
        }

        (await kernel.SettleAsync()).Last.Should().BeOfType<MachineRunStep.Ended>().Which.Row.Outcome.Should().Be(MachineRunOutcome.Completed);
    }

    [Fact]
    public async Task A_delivery_whose_lookup_fails_four_times_ends_the_run_failed_with_the_lookup_code()
    {
        var rig = await KernelRig.GrantedAsync(Trigger());
        var (kernel, _) = await rig.ActiveAsync();
        rig.Leaves!.BeforeDeliver = (_, _) => throw LookupFailed();
        kernel.Deliver(rig.Delivery());
        MachineRunStep last = new MachineRunStep.Idle();

        for (var attempt = 0; attempt < 4 && last is MachineRunStep.Idle; attempt++)
        {
            last = (await kernel.SettleAsync()).Last;
            if (last is MachineRunStep.Idle)
                AdvanceToTheWake(rig, kernel);
        }

        last.Should().BeOfType<MachineRunStep.Ended>().Which.Row.Outcome.Should().Be(MachineRunOutcome.Failed);
        rig.Store.ImageOf(rig.ExecutionId).Ending!.Failure!.Code.Should().Be(MachineRules.WakeLookupFailed);
        rig.Store.Batches.Last().Ending!.Status.Should().Be(WorkflowExecutionStatus.Failed);
    }

    [Fact]
    public async Task A_cancel_while_a_wake_is_built_applies_nothing_from_it_and_the_next_step_applies_the_cancel()
    {
        var rig = await KernelRig.GrantedAsync(Trigger());
        var (kernel, _) = await rig.ActiveAsync();
        var reached = new TaskCompletionSource();
        rig.Leaves!.BeforeDeliver = async (_, token) =>
        {
            reached.SetResult();
            await Task.Delay(Timeout.Infinite, token);
        };
        var commits = rig.Store.Commits.Count;
        kernel.Deliver(rig.Delivery());
        var step = Task.Run(() => kernel.StepAsync(CancellationToken.None));
        await reached.Task;

        kernel.Cancel().Should().Be(MachineRunSignal.Noted);
        (await step).Should().BeOfType<MachineRunStep.Continue>();

        rig.Store.Commits.Count.Should().Be(commits, "the wake applied nothing");
        rig.Store.Row(rig.ExecutionId).State.Should().Be(MachineRunState.Parked);
        var (last, _) = await kernel.SettleAsync();
        last.Should().BeOfType<MachineRunStep.Ended>().Which.Row.Outcome.Should().Be(MachineRunOutcome.Cancelled);
        rig.Observer.Events.OfType<NodeWoke>().Should().BeEmpty("the run never woke");
    }

    [Fact]
    public async Task A_host_stop_while_a_wake_is_built_answers_stopped_and_leaves_the_run_parked_for_the_next_activation()
    {
        var rig = await KernelRig.GrantedAsync(Trigger());
        var (kernel, _) = await rig.ActiveAsync();
        using var stop = new CancellationTokenSource();
        var reached = new TaskCompletionSource();
        rig.Leaves!.BeforeDeliver = async (_, token) =>
        {
            reached.SetResult();
            await Task.Delay(Timeout.Infinite, token);
        };
        kernel.Deliver(rig.Delivery());
        var step = Task.Run(() => kernel.StepAsync(stop.Token));
        await reached.Task;

        await stop.CancelAsync();

        (await step).Should().BeOfType<MachineRunStep.Stopped>();
        rig.Store.Row(rig.ExecutionId).State.Should().Be(MachineRunState.Parked);
        await kernel.Invoking(k => k.StepAsync(CancellationToken.None)).Should().ThrowAsync<InvalidOperationException>();
    }

    [Fact]
    public async Task A_host_stop_in_the_middle_of_an_idempotent_leaf_is_recovered_by_the_next_activation_with_one_recovered_start()
    {
        var rig = await KernelRig.GrantedAsync(Chain());
        var kernel = rig.NewKernel();
        await kernel.ActivateAsync(CancellationToken.None);
        using var stop = new CancellationTokenSource();
        rig.Leaves!.BeforeLeaf = async (_, token) =>
        {
            await stop.CancelAsync();
            await Task.Delay(Timeout.Infinite, token);
        };

        var step = await kernel.StepAsync(stop.Token);

        step.Should().BeOfType<MachineRunStep.Stopped>();
        rig.Store.ImageOf(rig.ExecutionId).Pending.Should().BeOfType<RunImageStarted>();
        var resumed = await rig.RunToEndAsync();
        resumed.End.Should().Be(KernelEnd.Ended);
        rig.Observer.Events.OfType<NodeStarted>().Count(started => started.Recovered).Should().Be(1);
        rig.Store.Row(rig.ExecutionId).Outcome.Should().Be(MachineRunOutcome.Completed);
    }

    [Fact]
    public async Task A_host_stop_in_the_middle_of_a_leaf_that_is_not_idempotent_ends_the_run_failed_at_the_next_activation_without_running_the_leaf_again()
    {
        var rig = await KernelRig.GrantedAsync(Of(CoreWorld.Chain(["a", "b"], idempotent: false)));
        var kernel = rig.NewKernel();
        await kernel.ActivateAsync(CancellationToken.None);
        using var stop = new CancellationTokenSource();
        rig.Leaves!.BeforeLeaf = async (_, token) =>
        {
            await stop.CancelAsync();
            await Task.Delay(Timeout.Infinite, token);
        };
        await kernel.StepAsync(stop.Token);

        var resumed = await rig.RunToEndAsync();

        resumed.End.Should().Be(KernelEnd.Ended);
        rig.Store.ImageOf(rig.ExecutionId).Ending!.Failure!.Code.Should().Be(WorkflowRunRecoverySweep.NotIdempotentReason);
        rig.Leaves!.Runs.Should().Be(0, "the leaf is not run again");
        rig.Store.Row(rig.ExecutionId).Outcome.Should().Be(MachineRunOutcome.Failed);
    }

    [Fact]
    public async Task A_block_this_host_may_not_run_moves_the_run_without_committing_and_closes_the_kernel()
    {
        var rig = await KernelRig.GrantedAsync(Chain());
        rig.Eligibility.Answer = _ => new MachineEligibility.HostIneligible();
        var kernel = rig.NewKernel();
        await kernel.ActivateAsync(CancellationToken.None);
        var commits = rig.Store.Commits.Count;

        var step = await kernel.StepAsync(CancellationToken.None);

        step.Should().BeOfType<MachineRunStep.Migrate>();
        rig.Store.Commits.Count.Should().Be(commits);
        rig.Leaves!.Runs.Should().Be(0);
        kernel.Wake().Should().Be(MachineRunSignal.Dropped);
        await kernel.Invoking(k => k.StepAsync(CancellationToken.None)).Should().ThrowAsync<InvalidOperationException>();
    }

    [Fact]
    public async Task A_block_that_is_unavailable_is_retried_at_the_retry_interval_and_runs_once_it_is_back()
    {
        var rig = await KernelRig.GrantedAsync(Chain());
        var unavailable = 3;
        rig.Eligibility.Answer = _ => unavailable-- > 0 ? new MachineEligibility.BlockUnavailable() : new MachineEligibility.Eligible();
        var kernel = rig.NewKernel();
        await kernel.ActivateAsync(CancellationToken.None);
        MachineRunStep last = new MachineRunStep.Idle();

        for (var tick = 0; tick < 3; tick++)
        {
            last = (await kernel.SettleAsync()).Last;
            last.Should().BeOfType<MachineRunStep.Idle>();
            rig.Scheduler.Wake!.At.Should().Be(rig.World.Clock.GetUtcNow() + TimeSpan.FromMinutes(1));
            rig.Leaves!.Runs.Should().Be(0);
            AdvanceToTheWake(rig, kernel);
        }

        (await kernel.SettleAsync()).Last.Should().BeOfType<MachineRunStep.Ended>().Which.Row.Outcome.Should().Be(MachineRunOutcome.Completed);
    }

    [Fact]
    public async Task A_block_that_stays_unavailable_for_the_give_up_time_ends_the_run_failed_as_not_registered()
    {
        var rig = await KernelRig.GrantedAsync(Chain());
        rig.Eligibility.Answer = _ => new MachineEligibility.BlockUnavailable();
        var kernel = rig.NewKernel();
        await kernel.ActivateAsync(CancellationToken.None);
        MachineRunStep last = new MachineRunStep.Idle();

        for (var tick = 0; tick < 100 && last is MachineRunStep.Idle; tick++)
        {
            last = (await kernel.SettleAsync()).Last;
            if (last is MachineRunStep.Idle)
                AdvanceToTheWake(rig, kernel);
        }

        last.Should().BeOfType<MachineRunStep.Ended>();
        rig.World.Clock.GetUtcNow().Should().Be(T.AddSeconds(3600));
        rig.Store.ImageOf(rig.ExecutionId).Ending!.Failure!.Code.Should().Be(MachineRules.BlockNotRegistered);
        rig.Store.Row(rig.ExecutionId).Outcome.Should().Be(MachineRunOutcome.Failed);
        rig.Leaves!.Runs.Should().Be(0);
    }

    [Fact]
    public async Task An_image_of_another_program_ends_the_run_by_name_and_closes_its_history()
    {
        var rig = await KernelRig.GrantedAsync(Chain());
        rig.Programs.Root = _ => Of(CoreWorld.Chain(["x", "y"])).Compiled.Root();

        var activation = await rig.NewKernel().ActivateAsync(CancellationToken.None);

        activation.Should().BeOfType<MachineRunActivation.Ended>().Which.Row.Outcome.Should().Be(MachineRunOutcome.Failed);
        var image = rig.Store.ImageOf(rig.ExecutionId);
        image.Ending!.Failure!.Code.Should().Be(RunImageRules.ProgramMismatch);
        image.Pending.Should().BeOfType<RunImageNotPending>();
        rig.Store.Batches.Last().Ending!.Status.Should().Be(WorkflowExecutionStatus.Failed);
        rig.Store.Batches.Last().Ending!.ErrorMessage.Should().Contain("program");
    }

    [Fact]
    public async Task An_image_that_does_not_read_ends_the_run_by_name_and_is_written_back_byte_for_byte()
    {
        var rig = await KernelRig.GrantedAsync(Chain());
        var garbage = "{}"u8.ToArray();
        rig.Store.Overwrite(rig.ExecutionId, garbage);

        var activation = await rig.NewKernel().ActivateAsync(CancellationToken.None);

        activation.Should().BeOfType<MachineRunActivation.Ended>().Which.Row.Outcome.Should().Be(MachineRunOutcome.Failed);
        rig.Store.BytesOf(rig.ExecutionId).Should().Equal(garbage);
        rig.Store.Commits.Last().Target.Should().Be(new MachineRunTarget.Finished(MachineRunOutcome.Failed));
        rig.Store.Batches.Last().Ending!.Status.Should().Be(WorkflowExecutionStatus.Failed);
    }

    [Fact]
    public async Task A_history_cursor_that_does_not_read_ends_the_run_by_name_with_no_history()
    {
        var rig = await KernelRig.GrantedAsync(Chain());
        rig.Store.OverwriteCursor(rig.ExecutionId, "not a cursor");
        var batches = rig.Store.Batches.Count;

        var activation = await rig.NewKernel().ActivateAsync(CancellationToken.None);

        activation.Should().BeOfType<MachineRunActivation.Ended>();
        rig.Store.ImageOf(rig.ExecutionId).Ending!.Failure!.Code.Should().Be(MachineHistoryRules.CursorMalformed);
        rig.Store.Batches.Count.Should().Be(batches);
        rig.Store.Commits.Last().History.Should().BeNull();
    }

    [Fact]
    public async Task A_callee_whose_owner_changed_is_another_program_and_ends_the_run_by_name()
    {
        var world = CallPrograms.Of("call: a callee of one leaf").Create();
        var rig = await KernelRig.GrantedAsync(world);
        rig.Programs.Root = _ => ProgramChange.WithAnotherCalleeOwner(world.Compiled).Root();

        var activation = await rig.NewKernel().ActivateAsync(CancellationToken.None);

        activation.Should().BeOfType<MachineRunActivation.Ended>();
        rig.Store.ImageOf(rig.ExecutionId).Ending!.Failure!.Code.Should().Be(RunImageRules.ProgramMismatch);
    }

    [Fact]
    public async Task A_callee_that_the_source_no_longer_has_ends_the_run_by_name_when_the_program_is_linked_again()
    {
        var world = CallPrograms.Of("call: a callee of one leaf").Create();
        var rig = await KernelRig.GrantedAsync(world);
        rig.Programs.Root = _ => world.Compiled.Root() with { Callees = new NoCallees() };

        var activation = await rig.NewKernel().ActivateAsync(CancellationToken.None);

        activation.Should().BeOfType<MachineRunActivation.Ended>();
        rig.Store.ImageOf(rig.ExecutionId).Ending!.Failure!.Code.Should().Be("machine-link-callee-unavailable");
    }

    private sealed class NoCallees : IMachineCalleeSource
    {
        public ValueTask<MachineCallee?> LoadAsync(Guid workflowId, Guid versionId, CancellationToken cancellationToken) => ValueTask.FromResult<MachineCallee?>(null);
    }

    [Fact]
    public async Task A_commit_that_ends_by_name_and_finds_another_writer_loses_the_run()
    {
        var rig = await KernelRig.GrantedAsync(Chain());
        rig.Store.Overwrite(rig.ExecutionId, "{}"u8.ToArray());
        rig.Store.Script = _ => new MachineRunCommitResult.Conflict(rig.Store.Row(rig.ExecutionId));

        var activation = await rig.NewKernel().ActivateAsync(CancellationToken.None);

        activation.Should().BeOfType<MachineRunActivation.Lost>();
    }

    [Fact]
    public async Task A_leaf_host_that_answers_nothing_to_a_due_wake_is_refused_by_name()
    {
        var rig = await KernelRig.GrantedAsync(Trigger(TimeSpan.FromSeconds(60)));
        rig.WrapLeaves = inner => new NullResumeHost(inner);
        var (kernel, _) = await rig.ActiveAsync();
        AdvanceToTheWake(rig, kernel);

        var settle = () => kernel.SettleAsync();

        (await settle.Should().ThrowAsync<MachineKernelException>()).Which.Code.Should().Be(MachineKernelRules.WakeNotAnswered);
    }

    private sealed class NullResumeHost(IMachineLeafHost inner) : IMachineLeafHost
    {
        public Task<MachineInput> RunAsync(MachineProgram program, RunImage image, InvokeLeaf invoke, CancellationToken cancellationToken) =>
            inner.RunAsync(program, image, invoke, cancellationToken);

        public Task<MachineInput?> ResumeAsync(MachineProgram program, RunImage image, MachineDue due, CancellationToken cancellationToken) =>
            Task.FromResult<MachineInput?>(null);

        public Task<MachineInput?> DeliverAsync(MachineProgram program, RunImage image, MachineWakeDelivery delivery, CancellationToken cancellationToken) =>
            inner.DeliverAsync(program, image, delivery, cancellationToken);

        public ValueTask ReleaseAsync(CancellationToken cancellationToken) => inner.ReleaseAsync(cancellationToken);
    }
}
