using AwesomeAssertions;
using ReeveWorkflow.Core.Hosting;
using ReeveWorkflow.Machine.Kernel;
using static ReeveWorkflow.Machine.Tests.Kernel.KernelWorlds;

namespace ReeveWorkflow.Machine.Tests.Kernel;

public sealed class KernelBackstopTests
{
    [Fact]
    public async Task A_run_that_never_parks_calls_the_scheduler_not_once_from_its_activation_to_its_end()
    {
        using var rig = await KernelRig.GrantedAsync(Chain());

        (await rig.RunToEndAsync()).End.Should().Be(KernelEnd.Ended);

        (rig.Scheduler.BackstopCalls, rig.Scheduler.WakeCalls).Should().Be((0, 0));
    }

    [Fact]
    public async Task The_first_park_arms_the_backstop_before_it_is_committed()
    {
        using var rig = await KernelRig.GrantedAsync(Sleep(60_000));

        await rig.ActiveAsync();

        rig.Journal.Should().ContainInOrder("leaf:a", "backstop:True", "commit:Parked");
        rig.Scheduler.Backstop.Should().BeTrue();
    }

    [Fact]
    public async Task A_run_that_was_woken_holds_the_backstop_until_it_ends()
    {
        using var rig = await KernelRig.GrantedAsync(Trigger());
        var (kernel, _) = await rig.ActiveAsync();
        var held = new List<bool>();
        rig.Leaves!.BeforeLeaf = (_, _) =>
        {
            held.Add(rig.Scheduler.Backstop);
            return Task.CompletedTask;
        };
        kernel.Deliver(rig.Delivery());

        (await kernel.SettleAsync()).Last.Should().BeOfType<MachineRunStep.Ended>();

        held.Should().Equal(true);
        rig.Scheduler.Backstop.Should().BeFalse();
    }

    [Fact]
    public async Task A_delivery_whose_predicate_stays_false_makes_no_scheduler_call()
    {
        using var rig = await KernelRig.GrantedAsync(Predicate());
        var (kernel, _) = await rig.ActiveAsync();
        var calls = (rig.Scheduler.BackstopCalls, rig.Scheduler.WakeCalls);
        kernel.Deliver(rig.Delivery(variables: Value(1))).Should().Be(MachineRunSignal.StartStepping);

        (await kernel.SettleAsync()).Last.Should().BeOfType<MachineRunStep.Idle>();

        rig.Journal.Should().Contain("deliver:k");
        (rig.Scheduler.BackstopCalls, rig.Scheduler.WakeCalls).Should().Be(calls);
    }

    [Fact]
    public async Task A_delivery_that_wakes_the_run_arms_the_backstop_before_it_is_committed()
    {
        using var rig = await KernelRig.GrantedAsync(Predicate());
        var (kernel, _) = await rig.ActiveAsync();
        var woken = rig.Journal.Count;
        kernel.Deliver(rig.Delivery(variables: Value(7))).Should().Be(MachineRunSignal.StartStepping);

        await kernel.SettleAsync();

        rig.Journal.Skip(woken).Should().ContainInOrder("deliver:k", "backstop:True", "commit:Running");
    }

    [Fact]
    public async Task A_commit_that_fails_after_a_delivery_leaves_the_backstop_armed()
    {
        using var rig = await KernelRig.GrantedAsync(Trigger());
        var (kernel, _) = await rig.ActiveAsync();
        var armedAtTheCommit = false;
        rig.Store.Script = _ =>
        {
            armedAtTheCommit = rig.Scheduler.Backstop;
            throw new InvalidOperationException("the store is down");
        };
        kernel.Deliver(rig.Delivery());

        await kernel.Invoking(k => k.SettleAsync()).Should().ThrowAsync<InvalidOperationException>();

        armedAtTheCommit.Should().BeTrue();
        rig.Scheduler.Backstop.Should().BeTrue();
    }

    [Fact]
    public async Task A_delivery_queued_while_the_first_park_loses_its_commit_answer_leaves_the_backstop_armed()
    {
        using var rig = await KernelRig.GrantedAsync(Trigger());
        var kernel = rig.NewKernel();
        await kernel.ActivateAsync(CancellationToken.None);
        var delivery = rig.Delivery(sequence: 1);
        rig.Store.BeforeCommit = commit =>
        {
            if (commit.Target is MachineRunTarget.Parked)
                kernel.Deliver(delivery);
            return Task.CompletedTask;
        };
        rig.Store.LostAnswer = commit => commit.Target is MachineRunTarget.Parked ? new InvalidOperationException("the answer was lost") : null;

        await kernel.Invoking(k => k.SettleAsync()).Should().ThrowAsync<InvalidOperationException>();

        rig.Scheduler.Backstop.Should().BeTrue();
    }

    [Fact]
    public async Task A_cancel_of_a_run_that_never_parked_arms_the_backstop_before_anything_is_committed()
    {
        using var rig = await KernelRig.GrantedAsync(Chain());
        var kernel = rig.NewKernel();
        await kernel.ActivateAsync(CancellationToken.None);
        rig.Store.Script = _ => throw new InvalidOperationException("the store is down");
        kernel.Cancel();

        await kernel.Invoking(k => k.StepAsync(CancellationToken.None)).Should().ThrowAsync<InvalidOperationException>();

        rig.Scheduler.Backstop.Should().BeTrue();
    }

    private static Dictionary<string, object?> Value(int value) => new() { ["value"] = value };
}
