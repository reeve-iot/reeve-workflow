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
    public async Task A_run_on_its_way_from_its_first_park_is_covered_at_each_commit()
    {
        using var rig = await KernelRig.GrantedAsync(Trigger());
        var (kernel, _) = await rig.ActiveAsync();
        var covered = new List<bool>();
        rig.Store.BeforeCommit = commit =>
        {
            if (commit.Target is MachineRunTarget.Running)
                covered.Add(rig.Scheduler.Backstop);
            return Task.CompletedTask;
        };
        kernel.Deliver(rig.Delivery());

        (await kernel.SettleAsync()).Last.Should().BeOfType<MachineRunStep.Ended>();

        covered.Should().NotBeEmpty().And.OnlyContain(armed => armed);
    }

    [Fact]
    public async Task A_cancel_of_a_run_that_never_parked_makes_no_scheduler_call_and_is_applied_by_the_step_after_a_throw()
    {
        using var rig = await KernelRig.GrantedAsync(Chain());
        var kernel = rig.NewKernel();
        await kernel.ActivateAsync(CancellationToken.None);
        var failing = true;
        rig.Store.Script = _ => failing ? throw new InvalidOperationException("the store is down") : null;
        kernel.Cancel();

        await kernel.Invoking(k => k.StepAsync(CancellationToken.None)).Should().ThrowAsync<InvalidOperationException>();
        failing = false;
        kernel.Wake().Should().Be(MachineRunSignal.StartStepping);

        (await kernel.SettleAsync()).Last.Should().BeOfType<MachineRunStep.Ended>().Which.Row.Outcome.Should().Be(MachineRunOutcome.Cancelled);
        rig.Scheduler.BackstopCalls.Should().Be(0);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Retries_of_a_wake_that_may_not_take_a_place_arm_the_backstop_once(bool delivered)
    {
        using var rig = await KernelRig.GrantedAsync(Trigger(delivered ? null : TimeSpan.FromMinutes(10)));
        var (kernel, _) = await rig.ActiveAsync();
        var calls = rig.Scheduler.BackstopCalls;
        var refused = 0;
        rig.Store.Script = commit =>
        {
            refused++;
            return new MachineRunCommitResult.PlaceTaken(rig.Store.Row(rig.ExecutionId));
        };
        if (delivered)
        {
            kernel.Deliver(rig.Delivery());
        }
        else
        {
            rig.World.Clock.SetUtcNow(T.AddMinutes(10));
            kernel.Wake();
        }

        (await kernel.SettleAsync()).Last.Should().BeOfType<MachineRunStep.Idle>();
        rig.World.Clock.SetUtcNow(rig.Scheduler.Wake!.At);
        kernel.Wake();
        (await kernel.SettleAsync()).Last.Should().BeOfType<MachineRunStep.Idle>();

        refused.Should().Be(2);
        rig.Scheduler.BackstopCalls.Should().Be(calls + 1);
        rig.Scheduler.Backstop.Should().BeTrue();
    }

    private static Dictionary<string, object?> Value(int value) => new() { ["value"] = value };
}
