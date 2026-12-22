using AwesomeAssertions;
using ReeveWorkflow.Abstractions;
using ReeveWorkflow.Core.Hosting;
using ReeveWorkflow.Core.Model;
using ReeveWorkflow.Machine.Kernel;
using ReeveWorkflow.Machine.Testing;
using ReeveWorkflow.Machine.Tests.Core;
using static ReeveWorkflow.Core.Tests.Compilation.CompilerTestGraphs;
using static ReeveWorkflow.Machine.Tests.Kernel.KernelWorlds;

namespace ReeveWorkflow.Machine.Tests.Kernel;

public sealed class KernelSleepTests
{
    private const int SleepMilliseconds = 60_000;

    private static MachineStepException LookupFailed() => new(MachineRules.WakeLookupFailed, "the lookup failed");

    private static void WakeAt(KernelRig rig, MachineRunKernel kernel, DateTimeOffset at)
    {
        rig.World.Clock.SetUtcNow(at);
        rig.Scheduler.Fired();
        kernel.Wake().Should().Be(MachineRunSignal.StartStepping);
    }

    private static void WakeWhenDue(KernelRig rig, MachineRunKernel kernel) => WakeAt(rig, kernel, rig.Scheduler.Due!.Value);

    private static async Task<(KernelRig Rig, MachineRunKernel Kernel)> AsleepAsync()
    {
        var rig = await KernelRig.GrantedAsync(Sleep(SleepMilliseconds));
        var (kernel, last) = await rig.ActiveAsync();
        last.Should().BeOfType<MachineRunStep.Idle>();
        return (rig, kernel);
    }

    private static int Asked(KernelRig rig) => rig.Journal.Count(entry => entry == "sleep-ends");

    [Theory]
    [InlineData(MachineRules.WaitBlockChanged)]
    [InlineData(WorkflowAbandonmentReasons.ScriptingDenied)]
    public async Task A_refusal_at_the_end_of_a_sleep_ends_the_run_failed_with_that_code_and_the_next_node_never_runs(string code)
    {
        var (rig, kernel) = await AsleepAsync();
        using var owned = rig;
        rig.Leaves!.BeforeSleepEnds = (_, _) => throw new MachineStepException(code, "refused");
        WakeWhenDue(rig, kernel);

        var (last, _) = await kernel.SettleAsync();

        last.Should().BeOfType<MachineRunStep.Ended>().Which.Row.Outcome.Should().Be(MachineRunOutcome.Failed);
        rig.Store.ImageOf(rig.ExecutionId).Ending!.Failure!.Code.Should().Be(code);
        rig.Store.Batches.Last().Ending!.Status.Should().Be(WorkflowExecutionStatus.Failed);
        rig.Journal.Should().NotContain("leaf:b");
        rig.Observer.Events.OfType<NodeWoke>().Should().BeEmpty();
    }

    [Fact]
    public async Task A_sleep_whose_end_cannot_look_up_what_it_needs_applies_nothing_and_is_retried_without_a_limit()
    {
        var (rig, kernel) = await AsleepAsync();
        using var owned = rig;
        var failures = 8;
        rig.Leaves!.BeforeSleepEnds = (_, _) => failures-- > 0 ? throw LookupFailed() : Task.CompletedTask;
        var revision = rig.Store.Row(rig.ExecutionId).Revision;

        for (var attempt = 0; attempt < 8; attempt++)
        {
            WakeWhenDue(rig, kernel);
            (await kernel.SettleAsync()).Last.Should().BeOfType<MachineRunStep.Idle>();
            rig.Scheduler.Wake!.At.Should().Be(rig.World.Clock.GetUtcNow() + TimeSpan.FromMinutes(1));
            rig.Store.Row(rig.ExecutionId).Revision.Should().Be(revision, "nothing was applied or committed");
        }

        WakeWhenDue(rig, kernel);
        (await kernel.SettleAsync()).Last.Should().BeOfType<MachineRunStep.Ended>().Which.Row.Outcome.Should().Be(MachineRunOutcome.Completed);
        Asked(rig).Should().Be(9);
    }

    [Fact]
    public async Task A_firing_before_the_retry_of_a_failed_lookup_is_due_does_not_ask_the_host_again()
    {
        var (rig, kernel) = await AsleepAsync();
        using var owned = rig;
        rig.Leaves!.BeforeSleepEnds = (_, _) => throw LookupFailed();
        WakeWhenDue(rig, kernel);
        await kernel.SettleAsync();
        var retry = rig.Scheduler.Wake!.At;

        WakeAt(rig, kernel, retry.AddSeconds(-1));
        var (last, _) = await kernel.SettleAsync();

        last.Should().BeOfType<MachineRunStep.Idle>();
        Asked(rig).Should().Be(1);
        rig.Scheduler.Wake!.At.Should().Be(retry);
    }

    [Fact]
    public async Task A_leaf_host_that_does_not_implement_the_end_of_a_sleep_lets_the_run_complete()
    {
        using var rig = await KernelRig.GrantedAsync(Sleep(SleepMilliseconds));
        rig.WrapLeaves = inner => new HostWithoutSleepEnd(inner);
        var (kernel, _) = await rig.ActiveAsync();
        WakeWhenDue(rig, kernel);

        var (last, _) = await kernel.SettleAsync();

        last.Should().BeOfType<MachineRunStep.Ended>().Which.Row.Outcome.Should().Be(MachineRunOutcome.Completed);
    }

    [Fact]
    public async Task The_host_is_asked_once_when_the_sleep_is_due_with_the_run_still_parked_on_it_and_before_the_end_is_committed()
    {
        var (rig, kernel) = await AsleepAsync();
        using var owned = rig;
        var commits = rig.Store.Commits.Count;
        var parkedOnTheSleep = false;
        var commitsWhenAsked = -1;
        rig.Leaves!.BeforeSleepEnds = (image, _) =>
        {
            parkedOnTheSleep = image.Pending is RunImageWaiting { Spec: RunImageWaitSleep };
            commitsWhenAsked = rig.Store.Commits.Count;
            return Task.CompletedTask;
        };

        WakeAt(rig, kernel, T.AddMilliseconds(SleepMilliseconds - 1));
        await kernel.SettleAsync();
        Asked(rig).Should().Be(0, "the sleep is not due");
        WakeAt(rig, kernel, T.AddMilliseconds(SleepMilliseconds));
        var (last, _) = await kernel.SettleAsync();

        last.Should().BeOfType<MachineRunStep.Ended>();
        Asked(rig).Should().Be(1);
        parkedOnTheSleep.Should().BeTrue();
        commitsWhenAsked.Should().Be(commits);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_run_cancelled_while_the_host_is_asked_applies_nothing_of_the_sleep_and_ends_cancelled(bool hostReturnsNormally)
    {
        var (rig, kernel) = await AsleepAsync();
        using var owned = rig;
        var reached = new TaskCompletionSource();
        var release = new TaskCompletionSource();
        var given = CancellationToken.None;
        rig.Leaves!.BeforeSleepEnds = async (_, token) =>
        {
            given = token;
            reached.SetResult();
            if (hostReturnsNormally)
                await release.Task;
            else
                await Task.Delay(Timeout.Infinite, token);
        };
        var commits = rig.Store.Commits.Count;
        WakeWhenDue(rig, kernel);
        var step = Task.Run(() => kernel.StepAsync(CancellationToken.None));
        await reached.Task;

        kernel.Cancel().Should().Be(MachineRunSignal.Noted);
        release.SetResult();
        (await step).Should().BeOfType<MachineRunStep.Continue>();

        given.IsCancellationRequested.Should().BeTrue();
        rig.Store.Commits.Count.Should().Be(commits);
        var (last, _) = await kernel.SettleAsync();
        last.Should().BeOfType<MachineRunStep.Ended>().Which.Row.Outcome.Should().Be(MachineRunOutcome.Cancelled);
        rig.Observer.Events.OfType<NodeWoke>().Should().BeEmpty();
        rig.Journal.Should().NotContain("leaf:b");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_host_stop_while_the_host_is_asked_answers_stopped_and_the_next_activation_asks_again(bool hostReturnsNormally)
    {
        var (rig, kernel) = await AsleepAsync();
        using var owned = rig;
        using var stop = new CancellationTokenSource();
        rig.Leaves!.BeforeSleepEnds = async (_, token) =>
        {
            await stop.CancelAsync();
            if (!hostReturnsNormally)
                await Task.Delay(Timeout.Infinite, token);
        };
        var commits = rig.Store.Commits.Count;
        WakeWhenDue(rig, kernel);

        var step = await kernel.StepAsync(stop.Token);

        step.Should().BeOfType<MachineRunStep.Stopped>();
        rig.Store.Commits.Count.Should().Be(commits);
        rig.Store.Row(rig.ExecutionId).ParkedKind.Should().Be(MachineRunParkedKind.Sleep);
        var (_, last) = await rig.ActiveAsync();
        last.Should().BeOfType<MachineRunStep.Ended>().Which.Row.Outcome.Should().Be(MachineRunOutcome.Completed);
        Asked(rig).Should().Be(2);
    }

    [Fact]
    public async Task An_activation_of_a_run_whose_sleep_is_already_due_asks_the_host()
    {
        var (rig, _) = await AsleepAsync();
        using var owned = rig;
        rig.World.Clock.SetUtcNow(T.AddMilliseconds(SleepMilliseconds));

        var (_, last) = await rig.ActiveAsync();

        last.Should().BeOfType<MachineRunStep.Ended>().Which.Row.Outcome.Should().Be(MachineRunOutcome.Completed);
        Asked(rig).Should().Be(1);
    }

    private static async Task<(KernelRig Rig, MachineRunKernel Kernel)> AsleepInTheDebuggerAsync(params string[] breakpoints)
    {
        var rig = await KernelRig.GrantedAsync(Sleep(SleepMilliseconds));
        var kernel = rig.NewKernel();
        await kernel.ActivateAsync(CancellationToken.None);
        kernel.BeginDebug(breakpoints, new MachineDebugOptions());
        (await kernel.SettleAsync()).Last.Should().BeOfType<MachineRunStep.Idle>();
        return (rig, kernel);
    }

    [Fact]
    public async Task A_debugged_run_asks_the_host_at_the_wake_and_a_refusal_ends_it_failed()
    {
        var (rig, kernel) = await AsleepInTheDebuggerAsync();
        using var owned = rig;
        rig.Leaves!.BeforeSleepEnds = (_, _) => throw new MachineStepException(WorkflowAbandonmentReasons.ScriptingDenied, "refused");
        WakeWhenDue(rig, kernel);

        var (last, _) = await kernel.SettleAsync();

        last.Should().BeOfType<MachineRunStep.Ended>().Which.Row.Outcome.Should().Be(MachineRunOutcome.Failed);
        rig.Store.ImageOf(rig.ExecutionId).Ending!.Failure!.Code.Should().Be(WorkflowAbandonmentReasons.ScriptingDenied);
    }

    [Fact]
    public async Task A_debugged_run_with_a_breakpoint_after_the_sleep_asks_the_host_first_and_is_then_held_there()
    {
        var (rig, kernel) = await AsleepInTheDebuggerAsync("b");
        using var owned = rig;
        WakeWhenDue(rig, kernel);

        var (last, _) = await kernel.SettleAsync();

        last.Should().BeOfType<MachineRunStep.Held>().Which.Pause.Node.NodeId.Should().Be("b");
        Asked(rig).Should().Be(1);
        rig.Journal.Should().NotContain("leaf:b");
    }

    private static MachineWorld SleepInARegion(int sleepMilliseconds, int timeoutSeconds)
    {
        var body = ContainerPrograms.Canvas([ContainerPrograms.Lib("s", "WaitForDuration", ("DurationMs", sleepMilliseconds))], Edge("e0", "bin", "s"));
        var loop = ContainerPrograms.Box("f", "ForLoop", ContainerPrograms.Config(("To", 1), ("timeoutSeconds", timeoutSeconds)), ContainerPrograms.Body(body));
        return Of(CoreWorld.Custom(
            Graph([StartNode(), loop, ContainerPrograms.Output()], [Edge("e0", "start", "f"), Edge("o1", "f", "out", ("Iterations", "Count"))]),
            ContainerPrograms.Out(("Count", PortValueType.Int)), new RecordingLedger(), [], durableSleeps: ["WaitForDuration"]));
    }

    private static void ShouldHaveTimedOutTheRegion(KernelRig rig, MachineRunStep last)
    {
        last.Should().BeOfType<MachineRunStep.Ended>().Which.Row.Outcome.Should().Be(MachineRunOutcome.Failed);
        rig.Observer.Events.OfType<NodeFinished>().Should().Contain(finished => finished.Node.NodeId == "f" && finished.Status == WorkflowExecutionStepStatus.Failed);
        rig.Observer.Events.OfType<NodeWoke>().Should().BeEmpty();
    }

    [Fact]
    public async Task An_advance_that_does_not_end_a_sleep_does_not_ask_the_host()
    {
        using var rig = await KernelRig.GrantedAsync(SleepInARegion(SleepMilliseconds, timeoutSeconds: 5));
        var (kernel, _) = await rig.ActiveAsync();
        WakeAt(rig, kernel, T.AddSeconds(5));

        var (last, _) = await kernel.SettleAsync();

        ShouldHaveTimedOutTheRegion(rig, last);
        Asked(rig).Should().Be(0);
    }

    [Fact]
    public async Task A_deadline_that_passes_while_the_end_of_a_sleep_waits_for_its_retry_is_applied_without_asking_the_host_again()
    {
        using var rig = await KernelRig.GrantedAsync(SleepInARegion(10_000, timeoutSeconds: 30));
        var (kernel, _) = await rig.ActiveAsync();
        rig.Leaves!.BeforeSleepEnds = (_, _) => throw LookupFailed();
        WakeAt(rig, kernel, T.AddSeconds(10));
        (await kernel.SettleAsync()).Last.Should().BeOfType<MachineRunStep.Idle>();
        rig.Scheduler.Wake!.At.Should().BeAfter(T.AddSeconds(40));
        WakeAt(rig, kernel, T.AddSeconds(40));

        var (last, _) = await kernel.SettleAsync();

        ShouldHaveTimedOutTheRegion(rig, last);
        Asked(rig).Should().Be(1);
    }

    [Fact]
    public async Task A_host_failure_at_the_end_of_a_sleep_leaves_the_step_by_throwing_and_the_next_firing_asks_again()
    {
        var (rig, kernel) = await AsleepAsync();
        using var owned = rig;
        var failures = 1;
        rig.Leaves!.BeforeSleepEnds = (_, _) => failures-- > 0 ? throw new InvalidOperationException("the host is broken") : Task.CompletedTask;
        WakeWhenDue(rig, kernel);

        await kernel.Invoking(k => k.StepAsync(CancellationToken.None)).Should().ThrowAsync<InvalidOperationException>().WithMessage("*broken*");

        rig.Scheduler.Backstop.Should().BeTrue();
        rig.Store.Row(rig.ExecutionId).ParkedKind.Should().Be(MachineRunParkedKind.Sleep);
        WakeWhenDue(rig, kernel);
        (await kernel.SettleAsync()).Last.Should().BeOfType<MachineRunStep.Ended>().Which.Row.Outcome.Should().Be(MachineRunOutcome.Completed);
        Asked(rig).Should().Be(2);
    }

    private sealed class HostWithoutSleepEnd(IMachineLeafHost inner) : IMachineLeafHost
    {
        public Task<MachineInput> RunAsync(MachineProgram program, RunImage image, InvokeLeaf invoke, CancellationToken cancellationToken) =>
            inner.RunAsync(program, image, invoke, cancellationToken);

        public Task<MachineInput?> ResumeAsync(MachineProgram program, RunImage image, MachineDue due, CancellationToken cancellationToken) =>
            inner.ResumeAsync(program, image, due, cancellationToken);

        public Task<MachineInput?> DeliverAsync(MachineProgram program, RunImage image, MachineWakeDelivery delivery, CancellationToken cancellationToken) =>
            inner.DeliverAsync(program, image, delivery, cancellationToken);

        public ValueTask ReleaseAsync(CancellationToken cancellationToken) => inner.ReleaseAsync(cancellationToken);
    }
}
