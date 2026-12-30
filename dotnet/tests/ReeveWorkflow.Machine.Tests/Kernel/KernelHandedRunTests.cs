using AwesomeAssertions;
using ReeveWorkflow.Core.Hosting;
using ReeveWorkflow.Machine.Kernel;
using ReeveWorkflow.Machine.Tests.Core;
using static ReeveWorkflow.Machine.Tests.Kernel.KernelWorlds;

namespace ReeveWorkflow.Machine.Tests.Kernel;

public sealed class KernelHandedRunTests
{
    [Fact]
    public async Task A_kernel_handed_the_grant_reads_nothing_and_runs_a_repeatable_first_leaf_without_a_commit_before_it()
    {
        using var rig = await KernelRig.HandedAsync(Chain());
        rig.Store.FindFault = new InvalidOperationException("the row was read");

        var run = await rig.RunToEndAsync();

        run.Row!.Outcome.Should().Be(MachineRunOutcome.Completed);
        rig.Store.Commits.Should().HaveCount(3, "each leaf ends in one commit, and the start stored the first one as started");
        rig.Observer.Events.OfType<NodeStarted>().Select(started => (started.Node.ToString(), started.Recovered)).Should().Equal(("a", false), ("b", false), ("c", false));
    }

    [Fact]
    public async Task A_first_leaf_that_may_not_run_again_is_started_in_a_commit_of_its_own()
    {
        using var rig = await KernelRig.HandedAsync(Of(CoreWorld.Chain(["a"], idempotent: false)));

        rig.Store.ImageOf(rig.ExecutionId).Pending.Should().BeOfType<RunImageNotPending>();
        await rig.RunToEndAsync();

        rig.Store.Commits.Should().HaveCount(2);
        RunImageSerializer.Deserialize(rig.Store.Commits[0].Image).Pending.Should().BeOfType<RunImageStarted>();
    }

    [Fact]
    public async Task A_stale_grant_loses_the_run_at_its_first_commit_and_the_next_activation_reads_the_row()
    {
        using var rig = await KernelRig.HandedAsync(Of(CoreWorld.Chain(["a", "b"], idempotent: false)));
        var stale = rig.Granted!;
        rig.Observer.CrashAfterCommits = 1;
        await rig.RunToEndAsync();
        rig.Observer.CrashAfterCommits = null;
        var stored = rig.Store.BytesOf(rig.ExecutionId);
        rig.Granted = stale;

        var lost = await rig.RunToEndAsync();

        lost.End.Should().Be(KernelEnd.Lost);
        lost.Row.Should().Be(rig.Store.Row(rig.ExecutionId));
        rig.Leaves!.Runs.Should().Be(0);
        rig.Store.BytesOf(rig.ExecutionId).Should().Equal(stored);
        (await rig.RunToEndAsync()).End.Should().Be(KernelEnd.Ended);
    }

    [Fact]
    public async Task A_stale_grant_with_its_first_leaf_stored_runs_that_leaf_once_and_writes_nothing()
    {
        using var rig = await KernelRig.HandedAsync(Chain());
        var stale = rig.Granted!;
        await rig.RunToEndAsync();
        var ended = rig.Store.Row(rig.ExecutionId);
        rig.Granted = stale;

        var lost = await rig.RunToEndAsync();

        lost.End.Should().Be(KernelEnd.Lost);
        rig.Leaves!.Runs.Should().Be(1);
        rig.Store.Row(rig.ExecutionId).Should().Be(ended);
    }

    [Fact]
    public async Task A_kernel_refuses_the_grant_of_another_run_and_of_one_that_is_not_running()
    {
        using var rig = await KernelRig.HandedAsync(Chain());
        var granted = rig.Granted!;
        using var kernel = rig.NewKernel();

        var other = () => kernel.ActivateAsync(granted with { Row = granted.Row with { ExecutionId = Guid.NewGuid() } }, CancellationToken.None);
        var waiting = () => kernel.ActivateAsync(granted with { Row = granted.Row with { State = MachineRunState.Queued } }, CancellationToken.None);

        await other.Should().ThrowAsync<ArgumentException>();
        await waiting.Should().ThrowAsync<ArgumentException>();
        (await kernel.ActivateAsync(granted, CancellationToken.None)).Should().BeOfType<MachineRunActivation.Step>();
    }

    [Fact]
    public async Task A_first_leaf_a_crash_interrupted_before_any_commit_runs_again_as_recovered()
    {
        using var rig = await KernelRig.HandedAsync(Chain());
        var dropped = rig.NewKernel();
        await dropped.ActivateAsync(rig.Granted!, CancellationToken.None);
        rig.Leaves!.BeforeLeaf = (_, _) => throw new KernelCrash();
        await dropped.Invoking(kernel => kernel.StepAsync(CancellationToken.None)).Should().ThrowAsync<KernelCrash>();
        rig.Granted = null;

        var run = await rig.RunToEndAsync();

        run.Row!.Outcome.Should().Be(MachineRunOutcome.Completed);
        rig.Observer.Events.OfType<NodeStarted>().Where(started => started.Node.ToString() == "a").Select(started => started.Recovered).Should().Equal(false, true);
    }

    [Fact]
    public async Task A_cancel_before_the_first_step_ends_the_run_without_running_its_first_leaf()
    {
        using var rig = await KernelRig.HandedAsync(Chain());
        var kernel = rig.NewKernel();
        await kernel.ActivateAsync(rig.Granted!, CancellationToken.None);
        kernel.Cancel();

        var (last, _) = await kernel.SettleAsync();

        last.Should().BeOfType<MachineRunStep.Ended>().Which.Row.Outcome.Should().Be(MachineRunOutcome.Cancelled);
        rig.Leaves!.Runs.Should().Be(0);
        rig.Observer.Events.OfType<NodeStarted>().Should().BeEmpty();
    }

    [Fact]
    public async Task A_breakpoint_on_the_first_leaf_holds_a_run_whose_start_stored_it_as_started()
    {
        using var rig = await KernelRig.HandedAsync(Chain());
        var kernel = rig.NewKernel();
        await kernel.ActivateAsync(rig.Granted!, CancellationToken.None);
        kernel.BeginDebug(["a"], new MachineDebugOptions());

        var (last, _) = await kernel.SettleAsync();

        last.Should().BeOfType<MachineRunStep.Held>();
        rig.Leaves!.Runs.Should().Be(0);
    }

    [Fact]
    public async Task A_run_promoted_after_a_wait_starts_its_first_leaf_at_the_promotion_and_not_at_its_start()
    {
        using var rig = await KernelRig.HandedAsync(Chain());
        rig.World.Clock.SetUtcNow(T.AddMinutes(5));

        await rig.RunToEndAsync();

        rig.Observer.Events.OfType<NodeStarted>().First().At.Should().Be(T.AddMinutes(5));
    }

    [Fact]
    public async Task Each_step_that_gives_the_place_back_names_the_revision_of_that_commit_and_no_other_step_names_one()
    {
        using var rig = await KernelRig.HandedAsync(Trigger());
        var kernel = rig.NewKernel();
        await kernel.ActivateAsync(rig.Granted!, CancellationToken.None);

        var parking = await StepsAsync(kernel);
        var parked = rig.Store.Row(rig.ExecutionId);
        kernel.Deliver(rig.Delivery());
        var ending = await StepsAsync(kernel);

        parked.State.Should().Be(MachineRunState.Parked);
        parking.Concat(ending).Should().OnlyContain(step => step.PromoteWorkflow == step.ReleasedRevision.HasValue);
        parking.Select(step => step.ReleasedRevision).OfType<long>().Should().Equal(parked.Revision);
        ending.Select(step => step.ReleasedRevision).OfType<long>().Should().Equal(rig.Store.Row(rig.ExecutionId).Revision);
    }

    private static async Task<List<MachineRunStep>> StepsAsync(MachineRunKernel kernel)
    {
        var steps = new List<MachineRunStep> { await kernel.StepAsync(CancellationToken.None) };
        while (steps[^1] is MachineRunStep.Continue)
            steps.Add(await kernel.StepAsync(CancellationToken.None));
        return steps;
    }
}
