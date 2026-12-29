using AwesomeAssertions;
using ReeveWorkflow.Abstractions;
using ReeveWorkflow.Core.Execution;
using ReeveWorkflow.Core.Hosting;
using ReeveWorkflow.Core.Model;
using ReeveWorkflow.Machine.Kernel;
using ReeveWorkflow.Machine.Testing;
using ReeveWorkflow.Machine.Tests.Core;
using ReeveWorkflow.Machine.Tests.Leaf;
using static ReeveWorkflow.Core.Tests.Compilation.CompilerTestGraphs;
using static ReeveWorkflow.Machine.Tests.Kernel.KernelWorlds;

namespace ReeveWorkflow.Machine.Tests.Kernel;

public sealed class KernelFailureTests
{
    private static MachineStepException LookupFailed() => new(MachineRules.WakeLookupFailed, "the lookup failed");

    private static void AdvanceToTheWake(KernelRig rig, MachineRunKernel kernel)
    {
        var due = rig.Scheduler.Due!.Value;
        if (due > rig.World.Clock.GetUtcNow())
            rig.World.Clock.SetUtcNow(due);
        rig.Scheduler.Fired();
        kernel.Wake().Should().Be(MachineRunSignal.StartStepping);
    }

    [Fact]
    public async Task A_wake_that_is_due_and_cannot_look_up_what_it_needs_applies_nothing_and_is_retried_without_a_limit()
    {
        using var rig = await KernelRig.GrantedAsync(Trigger(TimeSpan.FromSeconds(60)));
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
        using var rig = await KernelRig.GrantedAsync(Trigger());
        var (kernel, _) = await rig.ActiveAsync();
        var failures = 3;
        rig.Leaves!.BeforeDeliver = (_, _) => failures-- > 0 ? throw LookupFailed() : Task.CompletedTask;
        kernel.Deliver(rig.Delivery());

        for (var attempt = 0; attempt < 3; attempt++)
        {
            var (last, _) = await kernel.SettleAsync();
            last.Should().BeOfType<MachineRunStep.Idle>().Which.KeepAlive.Should().BeTrue("a delivery is queued, so the host keeps the activation");
            rig.Scheduler.Wake!.Durable.Should().BeTrue("the retry is a durable wake, so a queued delivery needs no backstop");
            rig.Scheduler.Backstop.Should().BeFalse();
            rig.Store.Row(rig.ExecutionId).State.Should().Be(MachineRunState.Parked);
            AdvanceToTheWake(rig, kernel);
        }

        (await kernel.SettleAsync()).Last.Should().BeOfType<MachineRunStep.Ended>().Which.Row.Outcome.Should().Be(MachineRunOutcome.Completed);
    }

    [Fact]
    public async Task A_delivery_whose_lookup_fails_four_times_ends_the_run_failed_with_the_lookup_code()
    {
        using var rig = await KernelRig.GrantedAsync(Trigger());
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
        using var rig = await KernelRig.GrantedAsync(Trigger());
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
        using var rig = await KernelRig.GrantedAsync(Trigger());
        var (kernel, _) = await rig.ActiveAsync();
        using var stop = new CancellationTokenSource();
        var reached = new TaskCompletionSource();
        rig.Leaves!.BeforeDeliver = async (_, token) =>
        {
            reached.SetResult();
            await Task.Delay(Timeout.Infinite, token);
        };
        var delivery = rig.Delivery();
        kernel.Deliver(delivery);
        var step = Task.Run(() => kernel.StepAsync(stop.Token));
        await reached.Task;

        await stop.CancelAsync();

        (await step).Should().BeOfType<MachineRunStep.Stopped>().Which.Undelivered.Should().Equal([delivery]);
        rig.Store.Row(rig.ExecutionId).State.Should().Be(MachineRunState.Parked);
        await kernel.Invoking(k => k.StepAsync(CancellationToken.None)).Should().ThrowAsync<InvalidOperationException>();
    }

    [Fact]
    public async Task A_host_stop_in_the_middle_of_an_idempotent_leaf_is_recovered_by_the_next_activation_with_one_recovered_start()
    {
        using var rig = await KernelRig.GrantedAsync(Chain());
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
        using var rig = await KernelRig.GrantedAsync(Of(CoreWorld.Chain(["a", "b"], idempotent: false)));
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
        rig.Store.ImageOf(rig.ExecutionId).Ending!.Failure!.Code.Should().Be(MachineRunReasons.NotIdempotent);
        rig.Leaves!.Runs.Should().Be(0, "the leaf is not run again");
        rig.Store.Row(rig.ExecutionId).Outcome.Should().Be(MachineRunOutcome.Failed);
    }

    [Fact]
    public async Task A_block_this_host_may_not_run_moves_the_run_without_committing_and_closes_the_kernel()
    {
        using var rig = await KernelRig.GrantedAsync(Chain());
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
        using var rig = await KernelRig.GrantedAsync(Chain());
        var unavailable = 3;
        rig.Eligibility.Answer = _ => unavailable-- > 0 ? new MachineEligibility.BlockUnavailable() : new MachineEligibility.Eligible();
        var kernel = rig.NewKernel();
        await kernel.ActivateAsync(CancellationToken.None);
        MachineRunStep last = new MachineRunStep.Idle();

        for (var tick = 0; tick < 3; tick++)
        {
            last = (await kernel.SettleAsync()).Last;
            last.Should().BeOfType<MachineRunStep.Idle>().Which.KeepAlive.Should().BeTrue();
            rig.Scheduler.Wake!.At.Should().Be(rig.World.Clock.GetUtcNow() + TimeSpan.FromMinutes(1));
            rig.Leaves!.Runs.Should().Be(0);
            AdvanceToTheWake(rig, kernel);
        }

        (await kernel.SettleAsync()).Last.Should().BeOfType<MachineRunStep.Ended>().Which.Row.Outcome.Should().Be(MachineRunOutcome.Completed);
    }

    [Fact]
    public async Task A_block_that_stays_unavailable_for_the_give_up_time_ends_the_run_failed_as_not_registered()
    {
        using var rig = await KernelRig.GrantedAsync(Chain());
        rig.Eligibility.Answer = _ => new MachineEligibility.BlockUnavailable();
        var kernel = rig.NewKernel();
        await kernel.ActivateAsync(CancellationToken.None);
        MachineRunStep last = new MachineRunStep.Idle();

        var idles = 0;
        for (var tick = 0; tick < 100 && last is MachineRunStep.Idle; tick++)
        {
            last = (await kernel.SettleAsync()).Last;
            if (last is not MachineRunStep.Idle idle)
                continue;
            idle.KeepAlive.Should().BeTrue("the give-up counts in the kernel, and a collection would restart it");
            idles++;
            AdvanceToTheWake(rig, kernel);
        }

        idles.Should().BeGreaterThan(1);
        last.Should().BeOfType<MachineRunStep.Ended>();
        rig.World.Clock.GetUtcNow().Should().Be(T.AddSeconds(3600));
        rig.Store.ImageOf(rig.ExecutionId).Ending!.Failure!.Code.Should().Be(MachineRules.BlockNotRegistered);
        rig.Store.Row(rig.ExecutionId).Outcome.Should().Be(MachineRunOutcome.Failed);
        rig.Leaves!.Runs.Should().Be(0);
    }

    [Fact]
    public async Task A_give_up_that_a_region_deadline_interrupted_starts_again_at_the_next_block_that_is_refused()
    {
        var loop = ContainerPrograms.Box("f", "ForLoop", ContainerPrograms.Config(("To", 3), ("timeoutSeconds", 5)), ContainerPrograms.Body(ContainerPrograms.CountingBody()), ContainerPrograms.Policy(NodeErrorPolicy.EmitError), "Squares", PortValueType.Int);
        var world = ContainerPrograms.Of(
            [loop, ContainerPrograms.Lib("g", CountBlock.Id), ContainerPrograms.Output()],
            [Edge("e0", "start", "f"), Edge("e1", "f", "g"), Edge("o1", "g", "out")],
            ContainerPrograms.Out());
        using var rig = await KernelRig.GrantedAsync(Of(world));
        rig.Eligibility.Answer = id => id == CountBlock.Id ? new MachineEligibility.BlockUnavailable() : new MachineEligibility.Eligible();
        var kernel = rig.NewKernel();
        await kernel.ActivateAsync(CancellationToken.None);
        MachineRunStep last = (await kernel.SettleAsync()).Last;
        var firstRefusal = rig.World.Clock.GetUtcNow();
        AdvanceToTheWake(rig, kernel);
        var afterDeadline = rig.World.Clock.GetUtcNow();

        for (var tick = 0; tick < 100 && last is MachineRunStep.Idle; tick++)
        {
            last = (await kernel.SettleAsync()).Last;
            if (last is MachineRunStep.Idle)
                AdvanceToTheWake(rig, kernel);
        }

        afterDeadline.Should().BeAfter(firstRefusal.AddSeconds(5), "the region deadline passed while the first block was refused");
        last.Should().BeOfType<MachineRunStep.Ended>();
        rig.World.Clock.GetUtcNow().Should().Be(afterDeadline.Add(rig.Options.BlockUnavailableGiveUp), "the next refused block gets the full give-up");
        rig.Store.ImageOf(rig.ExecutionId).Ending!.Failure!.Code.Should().Be(MachineRules.BlockNotRegistered);
    }

    [Fact]
    public async Task A_region_deadline_that_ends_a_refusal_lets_the_run_sleep_without_keep_alive_and_a_refusal_after_the_sleep_gets_the_full_give_up()
    {
        var ledger = new RecordingLedger();
        var clock = new Microsoft.Extensions.Time.Testing.FakeTimeProvider(CoreWorld.Start);
        var loop = ContainerPrograms.Box("f", "ForLoop", ContainerPrograms.Config(("To", 3), ("timeoutSeconds", 5)), ContainerPrograms.Body(ContainerPrograms.CountingBody()), ContainerPrograms.Policy(NodeErrorPolicy.EmitError), "Squares", PortValueType.Int);
        var sleep = ContainerPrograms.Lib("s", "WaitForDuration", ("DurationMs", 600_000));
        var world = CoreWorld.Custom(
            Graph([StartNode(), loop, sleep, ContainerPrograms.Lib("g", CountBlock.Id), ContainerPrograms.Output()],
                [Edge("e0", "start", "f"), Edge("e1", "f", "s"), Edge("e2", "s", "g"), Edge("o1", "g", "out")]),
            ContainerPrograms.Out(), ledger, [new SourceBlock(), new CountBlock(ledger, true)], durableSleeps: ["WaitForDuration"], clock: clock);
        using var rig = await KernelRig.GrantedAsync(Of(world));
        rig.Eligibility.Answer = id => id == CountBlock.Id ? new MachineEligibility.BlockUnavailable() : new MachineEligibility.Eligible();
        var kernel = rig.NewKernel();
        await kernel.ActivateAsync(CancellationToken.None);
        (await kernel.SettleAsync()).Last.Should().BeOfType<MachineRunStep.Idle>().Which.KeepAlive.Should().BeTrue();
        AdvanceToTheWake(rig, kernel);

        var sleeping = (await kernel.SettleAsync()).Last;

        sleeping.Should().BeOfType<MachineRunStep.Idle>().Which.KeepAlive.Should().BeFalse("the refusal ended with the region deadline");
        AdvanceToTheWake(rig, kernel);
        var due = rig.World.Clock.GetUtcNow();
        MachineRunStep last = (await kernel.SettleAsync()).Last;
        for (var tick = 0; tick < 100 && last is MachineRunStep.Idle; tick++)
        {
            AdvanceToTheWake(rig, kernel);
            last = (await kernel.SettleAsync()).Last;
        }

        rig.Store.Row(rig.ExecutionId).Outcome.Should().Be(MachineRunOutcome.Failed);
        last.Should().BeOfType<MachineRunStep.Ended>();
        rig.World.Clock.GetUtcNow().Should().Be(due.Add(rig.Options.BlockUnavailableGiveUp));
        rig.Store.ImageOf(rig.ExecutionId).Ending!.Failure!.Code.Should().Be(MachineRules.BlockNotRegistered);
    }

    [Fact]
    public async Task An_image_of_another_program_ends_the_run_by_name_and_closes_its_history()
    {
        using var rig = await KernelRig.GrantedAsync(Chain());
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
        using var rig = await KernelRig.GrantedAsync(Chain());
        var garbage = "{}"u8.ToArray();
        rig.Store.Overwrite(rig.ExecutionId, garbage);

        var activation = await rig.NewKernel().ActivateAsync(CancellationToken.None);

        activation.Should().BeOfType<MachineRunActivation.Ended>().Which.Row.Outcome.Should().Be(MachineRunOutcome.Failed);
        rig.Store.BytesOf(rig.ExecutionId).Should().Equal(garbage);
        rig.Store.Commits.Last().Target.Should().Be(new MachineRunTarget.Finished(MachineRunOutcome.Failed));
        rig.Store.Batches.Last().Ending!.Status.Should().Be(WorkflowExecutionStatus.Failed);
    }

    [Fact]
    public async Task A_history_cursor_that_does_not_read_ends_the_run_by_name_with_an_ending_only_history_batch()
    {
        using var rig = await KernelRig.GrantedAsync(Chain());
        rig.Store.OverwriteCursor(rig.ExecutionId, "not a cursor");

        var activation = await rig.NewKernel().ActivateAsync(CancellationToken.None);

        activation.Should().BeOfType<MachineRunActivation.Ended>();
        rig.Store.ImageOf(rig.ExecutionId).Ending!.Failure!.Code.Should().Be(MachineHistoryRules.CursorMalformed);
        var batch = rig.Store.Commits.Last().History!.Batch;
        batch.Opened.Should().BeNull();
        batch.Steps.Should().BeEmpty();
        batch.Entries.Should().BeEmpty();
        batch.Ending!.Status.Should().Be(WorkflowExecutionStatus.Failed);
        batch.Ending.ErrorMessage.Should().Contain("cursor");
        MachineHistoryCursor.FromJson((await rig.Store.FindAsync(rig.ExecutionId))!.HistoryCursorJson).Ended.Should().BeTrue();
    }

    [Fact]
    public async Task A_source_that_reports_the_pinned_version_as_another_program_ends_the_run_by_that_code()
    {
        using var rig = await KernelRig.GrantedAsync(Chain());
        rig.Programs.Root = _ => throw new RunImageException(RunImageRules.ProgramMismatch, "The pinned version no longer compiles.");

        var activation = await rig.NewKernel().ActivateAsync(CancellationToken.None);

        activation.Should().BeOfType<MachineRunActivation.Ended>().Which.Row.Outcome.Should().Be(MachineRunOutcome.Failed);
        rig.Store.ImageOf(rig.ExecutionId).Ending!.Failure!.Code.Should().Be(RunImageRules.ProgramMismatch);
        rig.Store.Batches.Last().Ending!.ErrorMessage.Should().Contain("no longer compiles");
    }

    [Fact]
    public async Task A_source_that_throws_anything_else_leaves_the_run_as_it_was_and_a_later_activation_runs_it()
    {
        using var rig = await KernelRig.GrantedAsync(Chain());
        var before = rig.Store.Row(rig.ExecutionId);
        var image = rig.Store.BytesOf(rig.ExecutionId);
        var (backstops, wakes) = (rig.Scheduler.BackstopCalls, rig.Scheduler.WakeCalls);
        rig.Programs.Root = _ => throw new InvalidOperationException("The catalogue is still loading.");

        var activate = () => rig.NewKernel().ActivateAsync(CancellationToken.None);

        await activate.Should().ThrowAsync<InvalidOperationException>().WithMessage("*still loading*");
        rig.Store.Row(rig.ExecutionId).Should().Be(before);
        rig.Store.BytesOf(rig.ExecutionId).Should().Equal(image);
        (rig.Scheduler.BackstopCalls, rig.Scheduler.WakeCalls).Should().Be((backstops, wakes));
        rig.Programs.Root = null;
        var run = await rig.RunToEndAsync();
        run.Row!.Outcome.Should().Be(MachineRunOutcome.Completed);
    }

    [Fact]
    public async Task A_callee_whose_owner_changed_is_another_program_and_ends_the_run_by_name()
    {
        var world = CallPrograms.Of("call: a callee of one leaf").Create();
        using var rig = await KernelRig.GrantedAsync(world);
        rig.Programs.Root = _ => ProgramChange.WithAnotherCalleeOwner(world.Compiled).Root();

        var activation = await rig.NewKernel().ActivateAsync(CancellationToken.None);

        activation.Should().BeOfType<MachineRunActivation.Ended>();
        rig.Store.ImageOf(rig.ExecutionId).Ending!.Failure!.Code.Should().Be(RunImageRules.ProgramMismatch);
    }

    [Fact]
    public async Task A_callee_that_the_source_no_longer_has_ends_the_run_by_name_when_the_program_is_linked_again()
    {
        var world = CallPrograms.Of("call: a callee of one leaf").Create();
        using var rig = await KernelRig.GrantedAsync(world);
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
        using var rig = await KernelRig.GrantedAsync(Chain());
        rig.Store.Overwrite(rig.ExecutionId, "{}"u8.ToArray());
        rig.Store.Script = _ => new MachineRunCommitResult.Conflict(rig.Store.Row(rig.ExecutionId));

        var activation = await rig.NewKernel().ActivateAsync(CancellationToken.None);

        activation.Should().BeOfType<MachineRunActivation.Lost>();
    }

    [Fact]
    public async Task A_leaf_host_that_answers_nothing_to_a_due_wake_is_refused_by_name()
    {
        using var rig = await KernelRig.GrantedAsync(Trigger(TimeSpan.FromSeconds(60)));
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


    [Fact]
    public async Task A_delivery_lookup_that_succeeds_resets_the_count_of_failures_in_a_row_even_when_the_commit_then_finds_the_place_taken()
    {
        using var rig = await KernelRig.GrantedAsync(Trigger());
        var (kernel, _) = await rig.ActiveAsync();
        var failures = 3;
        var refuse = true;
        rig.Leaves!.BeforeDeliver = (_, _) => failures-- > 0 ? throw LookupFailed() : Task.CompletedTask;
        rig.Store.Script = commit => refuse && commit.Target is MachineRunTarget.Running ? new MachineRunCommitResult.PlaceTaken(rig.Store.Row(rig.ExecutionId)) : null;
        kernel.Deliver(rig.Delivery());

        for (var attempt = 0; attempt < 4; attempt++)
        {
            var (last, _) = await kernel.SettleAsync();
            last.Should().BeOfType<MachineRunStep.Idle>();
            AdvanceToTheWake(rig, kernel);
        }

        failures = 3;
        refuse = false;
        for (var attempt = 0; attempt < 3; attempt++)
        {
            var (last, _) = await kernel.SettleAsync();
            last.Should().BeOfType<MachineRunStep.Idle>("the three failures since the last success are not four in a row");
            AdvanceToTheWake(rig, kernel);
        }

        (await kernel.SettleAsync()).Last.Should().BeOfType<MachineRunStep.Ended>().Which.Row.Outcome.Should().Be(MachineRunOutcome.Completed);
    }

    [Fact]
    public async Task A_block_this_host_may_not_run_hands_back_the_deliveries_it_did_not_apply()
    {
        using var rig = await KernelRig.GrantedAsync(Trigger());
        var (kernel, _) = await rig.ActiveAsync();
        rig.Eligibility.Answer = _ => new MachineEligibility.HostIneligible();
        var first = rig.Delivery();
        var second = rig.Delivery();
        kernel.Deliver(first);
        kernel.Deliver(second);

        var (last, _) = await kernel.SettleAsync();

        last.Should().BeOfType<MachineRunStep.Migrate>().Which.Undelivered.Should().Equal([first, second]);
    }

    [Fact]
    public async Task A_block_this_host_may_not_run_does_not_move_a_run_that_is_cancelled_because_the_cancel_needs_no_leaf_host()
    {
        using var rig = await KernelRig.GrantedAsync(Chain());
        var kernel = rig.NewKernel();
        await kernel.ActivateAsync(CancellationToken.None);
        rig.Eligibility.Answer = _ =>
        {
            kernel.Cancel();
            return new MachineEligibility.HostIneligible();
        };

        var (last, _) = await kernel.SettleAsync();

        last.Should().BeOfType<MachineRunStep.Ended>().Which.Row.Outcome.Should().Be(MachineRunOutcome.Cancelled);
        rig.Leaves!.Runs.Should().Be(0);
    }

    [Fact]
    public async Task A_commit_that_loses_the_run_hands_back_the_deliveries_it_did_not_apply()
    {
        using var rig = await KernelRig.GrantedAsync(Trigger());
        var (kernel, _) = await rig.ActiveAsync();
        rig.Store.Replace(rig.ExecutionId, row => row with { Revision = row.Revision + 1 });
        var delivery = rig.Delivery();
        kernel.Deliver(delivery);

        var (last, _) = await kernel.SettleAsync();

        last.Should().BeOfType<MachineRunStep.Lost>().Which.Undelivered.Should().Equal([delivery]);
    }

    [Fact]
    public async Task A_step_that_throws_leaves_the_backstop_of_a_run_that_has_parked_armed_and_sets_no_wake_of_its_own()
    {
        using var rig = await KernelRig.GrantedAsync(Sleep(60_000));
        var (kernel, _) = await rig.ActiveAsync();
        rig.World.Clock.SetUtcNow(T.AddSeconds(60));
        kernel.Wake();
        rig.Store.Script = _ => throw new InvalidOperationException("the store is down");

        await kernel.Invoking(k => k.StepAsync(CancellationToken.None)).Should().ThrowAsync<InvalidOperationException>();

        rig.Scheduler.Backstop.Should().BeTrue();
        rig.Scheduler.Wake.Should().Be(new MachineWake(T.AddSeconds(60), false), "the wake of the sleep stays as it was");
    }

    [Fact]
    public async Task A_step_that_throws_in_a_trigger_park_keeps_the_durable_timeout_wake_and_the_next_firing_steps_again()
    {
        using var rig = await KernelRig.GrantedAsync(Trigger(TimeSpan.FromMinutes(10)));
        var (kernel, _) = await rig.ActiveAsync();
        var failing = true;
        rig.Store.Script = _ => failing ? throw new InvalidOperationException("the store is down") : null;
        kernel.Deliver(rig.Delivery());

        await kernel.Invoking(k => k.StepAsync(CancellationToken.None)).Should().ThrowAsync<InvalidOperationException>();

        rig.Scheduler.Wake.Should().Be(new MachineWake(T.AddMinutes(10), true));
        failing = false;
        AdvanceToTheWake(rig, kernel);
        (await kernel.SettleAsync()).Last.Should().BeOfType<MachineRunStep.Ended>();
    }

    [Fact]
    public async Task A_stop_while_a_due_timeout_is_built_keeps_the_wake_armed_and_the_next_activation_applies_the_timeout()
    {
        using var rig = await KernelRig.GrantedAsync(Trigger(TimeSpan.FromMinutes(10)));
        var (kernel, _) = await rig.ActiveAsync();
        using var stop = new CancellationTokenSource();
        rig.Leaves!.BeforeResume = async (_, token) =>
        {
            await stop.CancelAsync();
            await Task.Delay(Timeout.Infinite, token);
        };
        rig.World.Clock.SetUtcNow(T.AddMinutes(10));
        AdvanceToTheWake(rig, kernel);

        var step = await kernel.StepAsync(stop.Token);

        step.Should().BeOfType<MachineRunStep.Stopped>();
        rig.Scheduler.Wake.Should().Be(new MachineWake(T.AddMinutes(10), true));
        rig.Scheduler.Due.Should().Be(T.AddMinutes(11), "the wake fires again one period after it fired");
        rig.World.Clock.SetUtcNow(rig.Scheduler.Due!.Value);
        rig.Scheduler.Fired();
        var (_, last) = await rig.ActiveAsync();
        last.Should().BeOfType<MachineRunStep.Ended>();
        rig.Store.Row(rig.ExecutionId).State.Should().Be(MachineRunState.Finished);
    }

    [Fact]
    public async Task An_activation_that_throws_on_a_parked_trigger_with_a_due_timeout_is_repeated_by_the_next_firing_of_the_wake()
    {
        using var rig = await KernelRig.GrantedAsync(Trigger(TimeSpan.FromMinutes(10)));
        await rig.ActiveAsync();
        rig.World.Clock.SetUtcNow(T.AddMinutes(10));
        rig.Scheduler.Fired();
        rig.Store.FindFault = new InvalidOperationException("the store is down");

        await rig.NewKernel().Invoking(k => k.ActivateAsync(CancellationToken.None)).Should().ThrowAsync<InvalidOperationException>();

        rig.Scheduler.Wake.Should().Be(new MachineWake(T.AddMinutes(10), true));
        rig.Store.FindFault = null;
        rig.World.Clock.SetUtcNow(rig.Scheduler.Due!.Value);
        rig.Scheduler.Fired();
        var kernel = rig.NewKernel();
        (await kernel.ActivateAsync(CancellationToken.None)).Should().BeOfType<MachineRunActivation.Step>();
        (await kernel.SettleAsync()).Last.Should().BeOfType<MachineRunStep.Ended>();
        rig.Store.Row(rig.ExecutionId).State.Should().Be(MachineRunState.Finished);
    }

    [Fact]
    public async Task A_wake_that_fires_before_its_instant_is_set_again_so_that_it_fires_at_its_instant()
    {
        using var rig = await KernelRig.GrantedAsync(Trigger(TimeSpan.FromMinutes(10)));
        var (kernel, _) = await rig.ActiveAsync();
        var calls = rig.Scheduler.WakeCalls;

        kernel.Wake().Should().Be(MachineRunSignal.StartStepping);
        (await kernel.SettleAsync()).Last.Should().BeOfType<MachineRunStep.Idle>();

        rig.Scheduler.WakeCalls.Should().Be(calls + 1);
        rig.Scheduler.Wake.Should().Be(new MachineWake(T.AddMinutes(10), true));
        rig.Scheduler.Due.Should().Be(T.AddMinutes(10));
    }

    [Fact]
    public async Task A_wake_that_fired_early_is_set_again_when_its_instant_passes_between_the_decision_and_the_arming()
    {
        using var rig = await KernelRig.GrantedAsync(Trigger(TimeSpan.FromMinutes(10)));
        var (kernel, _) = await rig.ActiveAsync();
        var calls = rig.Scheduler.WakeCalls;
        PassTheInstantAfterTheNextReading(rig, T.AddMinutes(10));
        kernel.Wake().Should().Be(MachineRunSignal.StartStepping);

        (await kernel.StepAsync(CancellationToken.None)).Should().BeOfType<MachineRunStep.Idle>();

        rig.Scheduler.WakeCalls.Should().Be(calls + 1);
        rig.Scheduler.Due.Should().Be(T.AddMinutes(10));
    }

    [Fact]
    public async Task A_retry_wake_that_fired_early_is_set_again_when_its_instant_passes_between_the_decision_and_the_arming()
    {
        using var rig = await KernelRig.GrantedAsync(Trigger());
        var (kernel, _) = await rig.ActiveAsync();
        rig.Store.Script = commit => commit.Target is MachineRunTarget.Running ? new MachineRunCommitResult.PlaceTaken(rig.Store.Row(rig.ExecutionId)) : null;
        kernel.Deliver(rig.Delivery());
        (await kernel.SettleAsync()).Last.Should().BeOfType<MachineRunStep.Idle>();
        var calls = rig.Scheduler.WakeCalls;
        PassTheInstantAfterTheNextReading(rig, T.AddMinutes(1));
        kernel.Wake().Should().Be(MachineRunSignal.StartStepping);

        (await kernel.StepAsync(CancellationToken.None)).Should().BeOfType<MachineRunStep.Idle>();

        rig.Scheduler.WakeCalls.Should().Be(calls + 1);
        rig.Scheduler.Due.Should().Be(T.AddMinutes(1));
    }

    [Fact]
    public async Task A_due_wake_whose_place_is_taken_is_not_set_again_and_only_the_retry_is_armed()
    {
        using var rig = await KernelRig.GrantedAsync(Trigger(TimeSpan.FromMinutes(10)));
        var (kernel, _) = await rig.ActiveAsync();
        rig.Store.Script = commit => commit.Target is MachineRunTarget.Running ? new MachineRunCommitResult.PlaceTaken(rig.Store.Row(rig.ExecutionId)) : null;
        rig.World.Clock.SetUtcNow(T.AddMinutes(10));
        var armed = new List<MachineWake?>();
        rig.Scheduler.OnSetWake = armed.Add;
        kernel.Wake().Should().Be(MachineRunSignal.StartStepping);

        (await kernel.SettleAsync()).Last.Should().BeOfType<MachineRunStep.Idle>();

        armed.Should().Equal(new MachineWake(T.AddMinutes(11), true));
    }

    private static void PassTheInstantAfterTheNextReading(KernelRig rig, DateTimeOffset instant)
    {
        var tick = TimeSpan.FromMilliseconds(1);
        rig.World.Clock.SetUtcNow(instant - tick);
        rig.World.Clock.AutoAdvanceAmount = tick;
    }

    [Fact]
    public async Task A_delivery_whose_eligibility_check_throws_once_arms_nothing_and_the_next_step_delivers_it()
    {
        using var rig = await KernelRig.GrantedAsync(Trigger());
        var (kernel, _) = await rig.ActiveAsync();
        var calls = rig.Scheduler.BackstopCalls;
        rig.Scheduler.Backstop.Should().BeFalse("a trigger park without a timeout holds nothing");
        var failing = true;
        rig.Eligibility.Answer = _ => failing ? throw new InvalidOperationException("the pool is unreachable") : new MachineEligibility.Eligible();
        kernel.Deliver(rig.Delivery());

        await kernel.Invoking(k => k.StepAsync(CancellationToken.None)).Should().ThrowAsync<InvalidOperationException>();

        rig.Scheduler.BackstopCalls.Should().Be(calls);
        failing = false;
        kernel.Wake().Should().Be(MachineRunSignal.StartStepping);
        (await kernel.SettleAsync()).Last.Should().BeOfType<MachineRunStep.Ended>();
        rig.Scheduler.Backstop.Should().BeFalse();
    }

    [Fact]
    public async Task A_delivery_that_the_leaf_host_fails_on_once_arms_nothing_and_the_next_step_delivers_it()
    {
        using var rig = await KernelRig.GrantedAsync(Trigger());
        var (kernel, _) = await rig.ActiveAsync();
        var calls = rig.Scheduler.BackstopCalls;
        var failing = true;
        rig.Leaves!.BeforeDeliver = (_, _) => failing ? throw new InvalidOperationException("the pool dropped the call") : Task.CompletedTask;
        kernel.Deliver(rig.Delivery());

        await kernel.Invoking(k => k.StepAsync(CancellationToken.None)).Should().ThrowAsync<InvalidOperationException>();

        rig.Scheduler.BackstopCalls.Should().Be(calls);
        failing = false;
        kernel.Wake().Should().Be(MachineRunSignal.StartStepping);
        (await kernel.SettleAsync()).Last.Should().BeOfType<MachineRunStep.Ended>();
    }

    [Fact]
    public async Task A_cancel_whose_commit_throws_in_a_trigger_park_arms_nothing_and_the_next_step_applies_it()
    {
        using var rig = await KernelRig.GrantedAsync(Trigger());
        var (kernel, _) = await rig.ActiveAsync();
        var calls = rig.Scheduler.BackstopCalls;
        var failing = true;
        rig.Store.Script = _ => failing ? throw new InvalidOperationException("the store is down") : null;
        kernel.Cancel().Should().Be(MachineRunSignal.StartStepping);

        await kernel.Invoking(k => k.StepAsync(CancellationToken.None)).Should().ThrowAsync<InvalidOperationException>();

        rig.Scheduler.BackstopCalls.Should().Be(calls);
        failing = false;
        kernel.Wake().Should().Be(MachineRunSignal.StartStepping);
        (await kernel.SettleAsync()).Last.Should().BeOfType<MachineRunStep.Ended>().Which.Row.Outcome.Should().Be(MachineRunOutcome.Cancelled);
        rig.Scheduler.Backstop.Should().BeFalse();
    }

    [Theory]
    [InlineData(MachineRules.WaitBlockChanged)]
    [InlineData(WorkflowAbandonmentReasons.ScriptingDenied)]
    public async Task A_delivery_the_leaf_host_refuses_ends_the_run_by_name_instead_of_repeating(string code)
    {
        using var rig = await KernelRig.GrantedAsync(Trigger());
        var (kernel, _) = await rig.ActiveAsync();
        rig.Leaves!.BeforeDeliver = (_, _) => throw new MachineStepException(code, "the leaf host refused");
        kernel.Deliver(rig.Delivery());

        var (last, _) = await kernel.SettleAsync();

        last.Should().BeOfType<MachineRunStep.Ended>().Which.Row.Outcome.Should().Be(MachineRunOutcome.Failed);
        rig.Store.ImageOf(rig.ExecutionId).Ending!.Failure!.Code.Should().Be(code);
    }

    [Theory]
    [InlineData(MachineRules.WaitBlockChanged)]
    [InlineData(WorkflowAbandonmentReasons.ScriptingDenied)]
    public async Task A_due_wake_the_leaf_host_refuses_ends_the_run_by_name_instead_of_repeating(string code)
    {
        using var rig = await KernelRig.GrantedAsync(Trigger(TimeSpan.FromMinutes(10)));
        var (kernel, _) = await rig.ActiveAsync();
        rig.Leaves!.BeforeResume = (_, _) => throw new MachineStepException(code, "the leaf host refused");
        rig.World.Clock.SetUtcNow(T.AddMinutes(10));
        kernel.Wake();

        var (last, _) = await kernel.SettleAsync();

        last.Should().BeOfType<MachineRunStep.Ended>().Which.Row.Outcome.Should().Be(MachineRunOutcome.Failed);
        rig.Store.ImageOf(rig.ExecutionId).Ending!.Failure!.Code.Should().Be(code);
    }

    [Fact]
    public async Task A_paused_debug_run_that_meets_an_unavailable_block_says_to_keep_the_activation()
    {
        using var rig = await KernelRig.GrantedAsync(Chain());
        var kernel = rig.NewKernel();
        await kernel.ActivateAsync(CancellationToken.None);
        kernel.BeginDebug(["b"], new MachineDebugOptions());
        (await kernel.SettleAsync()).Last.Should().BeOfType<MachineRunStep.Held>();
        rig.Eligibility.Answer = _ => new MachineEligibility.BlockUnavailable();
        kernel.Wake();

        var (last, _) = await kernel.SettleAsync();

        last.Should().BeOfType<MachineRunStep.Idle>().Which.KeepAlive.Should().BeTrue("the debug state would be collected with the activation");
    }

    [Fact]
    public async Task A_pause_whose_arming_throws_is_announced_by_the_step_that_succeeds()
    {
        using var rig = await KernelRig.GrantedAsync(Chain());
        var kernel = rig.NewKernel();
        await kernel.ActivateAsync(CancellationToken.None);
        kernel.BeginDebug(["b"], new MachineDebugOptions());
        var fault = new InvalidOperationException("the scheduler is down");
        rig.Scheduler.OnSetWake = _ => throw fault;
        rig.Scheduler.BackstopFault = _ => fault;
        MachineRunStep? first = null;
        Exception? thrown = null;
        try
        {
            while (first is null or MachineRunStep.Continue)
                first = await kernel.StepAsync(CancellationToken.None);
        }
        catch (InvalidOperationException ex)
        {
            thrown = ex;
        }

        thrown.Should().BeSameAs(fault);
        rig.Scheduler.OnSetWake = null;
        rig.Scheduler.BackstopFault = null;

        var (last, _) = await kernel.SettleAsync();

        last.Should().BeOfType<MachineRunStep.Held>().Which.Announce.Should().NotBeNull();
    }

    [Fact]
    public async Task A_signal_that_arrives_while_the_activation_arms_the_schedule_is_dropped()
    {
        using var rig = await KernelRig.GrantedAsync(Trigger(TimeSpan.FromMinutes(10)));
        await rig.ActiveAsync();
        var kernel = rig.NewKernel();
        MachineRunSignal? cancel = null;
        MachineRunSignal? wake = null;
        rig.Scheduler.OnSetWake = _ =>
        {
            cancel = kernel.Cancel();
            wake = kernel.Wake();
        };

        await kernel.ActivateAsync(CancellationToken.None);

        cancel.Should().Be(MachineRunSignal.Dropped);
        wake.Should().Be(MachineRunSignal.Dropped);
    }

    [Fact]
    public async Task A_leaf_started_commit_that_ended_the_run_by_name_runs_no_leaf()
    {
        using var rig = await KernelRig.GrantedAsync(Chain());
        var ended = MachineHistoryCursor.Initial with { ExecutionId = rig.ExecutionId, Attempt = 1, Ended = true };
        rig.Store.OverwriteCursor(rig.ExecutionId, ended.ToJson());
        var kernel = rig.NewKernel();
        await kernel.ActivateAsync(CancellationToken.None);

        var (last, _) = await kernel.SettleAsync();

        last.Should().BeOfType<MachineRunStep.Ended>().Which.Row.Outcome.Should().Be(MachineRunOutcome.Failed);
        rig.Leaves!.Runs.Should().Be(0);
        rig.Store.ImageOf(rig.ExecutionId).Ending!.Failure!.Code.Should().Be(MachineHistoryRules.RunEnded);
    }

    [Fact]
    public async Task A_stored_ip_outside_the_program_ends_the_run_by_name_at_the_activation()
    {
        using var rig = await KernelRig.GrantedAsync(Chain());
        var image = rig.Store.ImageOf(rig.ExecutionId);
        rig.Store.Overwrite(rig.ExecutionId, RunImageSerializer.Serialize(image with { Ip = 9999 }).Utf8Json);

        var activation = await rig.NewKernel().ActivateAsync(CancellationToken.None);

        activation.Should().BeOfType<MachineRunActivation.Ended>().Which.Row.Outcome.Should().Be(MachineRunOutcome.Failed);
        rig.Store.ImageOf(rig.ExecutionId).Ending!.Failure!.Code.Should().Be(RunImageRules.IpOutsideProgram);
    }

    [Fact]
    public async Task A_stored_image_whose_pending_leaf_is_not_the_one_at_the_instruction_pointer_ends_the_run_by_name_at_the_activation()
    {
        using var rig = await KernelRig.GrantedAsync(Chain());
        var image = rig.Store.ImageOf(rig.ExecutionId);
        var started = image with { Pending = new RunImageStarted(RunImageNodePath.Of(MachineNodePath.Of("c")), T) };
        rig.Store.Overwrite(rig.ExecutionId, RunImageSerializer.Serialize(started).Utf8Json);

        var activation = await rig.NewKernel().ActivateAsync(CancellationToken.None);

        activation.Should().BeOfType<MachineRunActivation.Ended>().Which.Row.Outcome.Should().Be(MachineRunOutcome.Failed);
        rig.Store.ImageOf(rig.ExecutionId).Ending!.Failure!.Code.Should().Be(MachineRules.ImagePendingMismatch);
    }

    [Fact]
    public async Task A_firing_before_the_retry_of_an_unavailable_block_is_due_does_not_ask_again_and_runs_nothing()
    {
        using var rig = await KernelRig.GrantedAsync(Chain());
        var asked = 0;
        rig.Eligibility.Answer = _ =>
        {
            asked++;
            return new MachineEligibility.BlockUnavailable();
        };
        var kernel = rig.NewKernel();
        await kernel.ActivateAsync(CancellationToken.None);
        (await kernel.SettleAsync()).Last.Should().BeOfType<MachineRunStep.Idle>();

        kernel.Wake().Should().Be(MachineRunSignal.StartStepping);
        (await kernel.SettleAsync()).Last.Should().BeOfType<MachineRunStep.Idle>();

        asked.Should().Be(1);
        rig.Leaves!.Runs.Should().Be(0);
    }

    [Fact]
    public async Task An_observer_that_is_cancelled_on_the_leaf_started_commit_does_not_stop_the_leaf_and_the_failure_is_reported_as_data()
    {
        using var rig = await KernelRig.GrantedAsync(Of(CoreWorld.Chain(["a", "b"], idempotent: false)));
        var kernel = rig.NewKernel();
        await kernel.ActivateAsync(CancellationToken.None);
        var timeout = new TaskCanceledException("the observer timed out");
        rig.Observer.FailAtCommit = 1;
        rig.Observer.Failure = timeout;

        var (last, failures) = await kernel.SettleAllAsync();

        last.Should().BeOfType<MachineRunStep.Ended>().Which.Row.Outcome.Should().Be(MachineRunOutcome.Completed);
        failures.Should().Equal([timeout]);
        rig.Journal.Count(entry => entry == "leaf:a").Should().Be(1);
        rig.Observer.Events.OfType<NodeStarted>().Should().NotContain(started => started.Recovered);
    }

    [Fact]
    public async Task Failures_of_the_observer_and_of_the_release_after_a_park_are_reported_together_and_the_run_is_parked()
    {
        using var reference = await KernelRig.GrantedAsync(Trigger());
        await reference.ActiveAsync();
        using var rig = await KernelRig.GrantedAsync(Trigger());
        rig.WrapLeaves = leaves => new ReleaseThrows(leaves);
        rig.Observer.FailAtCommit = reference.Observer.Commits.Count;
        var kernel = rig.NewKernel();
        await kernel.ActivateAsync(CancellationToken.None);

        var (last, failures) = await kernel.SettleAllAsync();

        last.Should().BeOfType<MachineRunStep.Idle>();
        failures.Select(failure => failure.GetType()).Should().BeEquivalentTo([typeof(KernelCrash), typeof(InvalidOperationException)]);
        rig.Store.Row(rig.ExecutionId).State.Should().Be(MachineRunState.Parked);
        rig.Scheduler.Backstop.Should().BeFalse();
    }

    [Fact]
    public async Task A_post_commit_disarm_that_throws_on_the_commit_that_ends_the_run_still_answers_ended_with_the_failure()
    {
        using var rig = await KernelRig.GrantedAsync(Sleep(60_000));
        var fault = new InvalidOperationException("the reminder service is down");
        var (kernel, _) = await rig.ActiveAsync();
        rig.Scheduler.BackstopFault = armed => armed ? null : fault;
        rig.World.Clock.SetUtcNow(T.AddSeconds(60));
        kernel.Wake();

        var (last, failures) = await kernel.SettleAllAsync();

        last.Should().BeOfType<MachineRunStep.Ended>().Which.Row.Outcome.Should().Be(MachineRunOutcome.Completed);
        failures.Should().Equal([fault]);
        rig.Leaves!.Released.Should().Be(2);
    }

    [Fact]
    public async Task An_observer_failure_followed_by_a_host_stop_in_the_leaf_answers_stopped_with_the_deliveries_the_cancel_and_the_failure()
    {
        using var rig = await KernelRig.GrantedAsync(Chain());
        var kernel = rig.NewKernel();
        await kernel.ActivateAsync(CancellationToken.None);
        var failure = new InvalidOperationException("the observer failed");
        rig.Observer.FailAtCommit = 1;
        rig.Observer.Failure = failure;
        using var stop = new CancellationTokenSource();
        var delivery = new MachineRunDelivery("k", 1);
        rig.Leaves!.BeforeLeaf = async (_, token) =>
        {
            kernel.Deliver(delivery);
            kernel.Cancel();
            await stop.CancelAsync();
            await Task.Delay(Timeout.Infinite, token);
        };

        var step = await kernel.StepAsync(stop.Token);

        var stopped = step.Should().BeOfType<MachineRunStep.Stopped>().Subject;
        stopped.Undelivered.Should().Equal([delivery]);
        stopped.CancelPending.Should().BeTrue();
        stopped.Failures.Should().Equal([failure]);
    }

    [Fact]
    public async Task An_observer_failure_followed_by_a_conflict_answers_lost_with_the_deliveries_the_cancel_and_the_failure()
    {
        using var rig = await KernelRig.GrantedAsync(Chain());
        var kernel = rig.NewKernel();
        await kernel.ActivateAsync(CancellationToken.None);
        var failure = new InvalidOperationException("the observer failed");
        rig.Observer.FailAtCommit = 1;
        rig.Observer.Failure = failure;
        var delivery = new MachineRunDelivery("k", 1);
        rig.Leaves!.BeforeLeaf = (_, _) =>
        {
            kernel.Deliver(delivery);
            kernel.Cancel();
            rig.Store.Replace(rig.ExecutionId, row => row with { Revision = row.Revision + 1 });
            return Task.CompletedTask;
        };

        var (last, failures) = await kernel.SettleAllAsync();

        var lost = last.Should().BeOfType<MachineRunStep.Lost>().Subject;
        lost.Undelivered.Should().Equal([delivery]);
        lost.CancelPending.Should().BeTrue();
        failures.Should().Equal([failure]);
    }

    [Fact]
    public async Task A_cancel_that_was_acknowledged_and_not_applied_is_carried_by_the_lost_result()
    {
        using var rig = await KernelRig.GrantedAsync(Chain());
        var kernel = rig.NewKernel();
        await kernel.ActivateAsync(CancellationToken.None);
        rig.Store.Replace(rig.ExecutionId, row => row with { Revision = row.Revision + 1 });
        kernel.Cancel().Should().Be(MachineRunSignal.Noted);

        var (last, _) = await kernel.SettleAsync();

        last.Should().BeOfType<MachineRunStep.Lost>().Which.CancelPending.Should().BeTrue();
    }

    [Fact]
    public async Task A_cancel_that_arrives_after_a_migrate_answers_dropped_because_the_kernel_is_closed()
    {
        using var rig = await KernelRig.GrantedAsync(Chain());
        var kernel = rig.NewKernel();
        await kernel.ActivateAsync(CancellationToken.None);
        rig.Eligibility.Answer = _ => new MachineEligibility.HostIneligible();

        var (last, _) = await kernel.SettleAsync();

        last.Should().BeOfType<MachineRunStep.Migrate>();
        kernel.Cancel().Should().Be(MachineRunSignal.Dropped);
    }

    private sealed class ReleaseThrows(IMachineLeafHost inner) : IMachineLeafHost
    {
        public Task<MachineInput> RunAsync(MachineProgram program, RunImage image, InvokeLeaf invoke, CancellationToken cancellationToken) =>
            inner.RunAsync(program, image, invoke, cancellationToken);

        public Task<MachineInput?> ResumeAsync(MachineProgram program, RunImage image, MachineDue due, CancellationToken cancellationToken) =>
            inner.ResumeAsync(program, image, due, cancellationToken);

        public Task<MachineInput?> DeliverAsync(MachineProgram program, RunImage image, MachineWakeDelivery delivery, CancellationToken cancellationToken) =>
            inner.DeliverAsync(program, image, delivery, cancellationToken);

        public ValueTask ReleaseAsync(CancellationToken cancellationToken) => throw new InvalidOperationException("the pool scope would not close");
    }
}
