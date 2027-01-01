using AwesomeAssertions;
using ReeveWorkflow.Core.Expressions;
using ReeveWorkflow.Core.Hosting;
using ReeveWorkflow.Machine.Kernel;
using ReeveWorkflow.Machine.Testing;
using ReeveWorkflow.Machine.Tests.Core;
using static ReeveWorkflow.Machine.Tests.Kernel.KernelWorlds;

namespace ReeveWorkflow.Machine.Tests.Kernel;

public sealed class KernelRecheckTests
{
    private static readonly TimeSpan Interval = TimeSpan.FromSeconds(10);

    private static readonly MachineNodePath W = MachineNodePath.Of("w");

    private sealed class Helper : IHelperResolver
    {
        public string Value { get; set; } = "no";

        public ValueTask<IReadOnlyDictionary<HelperPath, NamespacePathCheckAnswer>> CheckAsync(IReadOnlyCollection<HelperPath> paths, CancellationToken cancellationToken) =>
            ValueTask.FromResult<IReadOnlyDictionary<HelperPath, NamespacePathCheckAnswer>>(paths.ToDictionary(path => path, _ => new NamespacePathCheckAnswer(NamespacePathCheck.Yes, "String")));

        public ValueTask<IReadOnlyDictionary<HelperPath, object?>> ReadAsync(IReadOnlyCollection<HelperPath> paths, CancellationToken cancellationToken) =>
            ValueTask.FromResult<IReadOnlyDictionary<HelperPath, object?>>(paths.ToDictionary(path => path, _ => (object?)Value));
    }

    private static MachineWorld Waits(Helper helper, TimeSpan? timeout = null, params (string Node, string Expected)[] nodes)
    {
        (string Node, string Expected)[] waits = nodes.Length == 0 ? [("w", "yes")] : nodes;
        return Of(WaitWorlds.Chain(
            [.. waits.Select(wait => wait.Node)], _ => true,
            (plan, _) =>
            {
                foreach (var (node, _) in waits)
                    plan.Recheck(node, Interval, ["k"], timeout);
            },
            definition => CoreWorld.Configure(definition, ("Condition", $"expr:${{helper.k}} == \"{waits.Single(wait => wait.Node == definition.Id).Expected}\"")),
            helpers: helper));
    }

    private static int Checks(KernelRig rig) => rig.Journal.Count(entry => entry == $"resume:{MachineDue.RecheckDue}");

    private static (long Revision, int Commits, int Observed, int Batches) Written(KernelRig rig) =>
        (rig.Store.Row(rig.ExecutionId).Revision, rig.Store.Commits.Count, rig.Observer.Commits.Count, rig.Store.Batches.Count);

    private static async Task<MachineRunStep> WokenAfterAsync(KernelRig rig, MachineRunKernel kernel, TimeSpan elapsed)
    {
        ((Microsoft.Extensions.Time.Testing.FakeTimeProvider)rig.World.Clock).Advance(elapsed);
        kernel.Wake().Should().Be(MachineRunSignal.StartStepping);
        return (await kernel.SettleAsync()).Last;
    }

    [Theory]
    [InlineData(10)]
    [InlineData(100)]
    public async Task Unsatisfied_checks_commit_nothing_and_the_satisfied_one_commits_once(int checks)
    {
        var helper = new Helper();
        using var rig = await KernelRig.GrantedAsync(Waits(helper));
        var (kernel, parked) = await rig.ActiveAsync();
        var written = Written(rig);
        var released = rig.Leaves!.Released;

        for (var check = 1; check < checks; check++)
        {
            (await WokenAfterAsync(rig, kernel, Interval)).Should().BeOfType<MachineRunStep.Idle>();
            rig.Scheduler.Wake!.At.Should().Be(rig.World.Clock.GetUtcNow() + Interval);
        }

        parked.Should().BeOfType<MachineRunStep.Idle>();
        Checks(rig).Should().Be(checks);
        Written(rig).Should().Be(written);
        rig.Leaves.Released.Should().Be(released + checks - 1);

        helper.Value = "yes";
        var ended = await WokenAfterAsync(rig, kernel, Interval);

        ended.Should().BeOfType<MachineRunStep.Ended>().Which.Row.Outcome.Should().Be(MachineRunOutcome.Completed);
        Written(rig).Commits.Should().Be(written.Commits + 1);
    }

    [Fact]
    public async Task The_timeout_ends_the_wait_while_checks_are_unsatisfied()
    {
        using var rig = await KernelRig.GrantedAsync(Waits(new Helper(), TimeSpan.FromSeconds(25)));
        var (kernel, _) = await rig.ActiveAsync();
        var written = Written(rig);

        await WokenAfterAsync(rig, kernel, Interval);
        await WokenAfterAsync(rig, kernel, Interval);
        rig.Scheduler.Wake!.At.Should().Be(T.AddSeconds(25));
        var ended = await WokenAfterAsync(rig, kernel, TimeSpan.FromSeconds(5));

        ended.Should().BeOfType<MachineRunStep.Ended>().Which.Row.Outcome.Should().Be(MachineRunOutcome.Completed);
        Written(rig).Commits.Should().Be(written.Commits + 1);
        rig.Observer.Events.OfType<NodeWoke>().Should().ContainSingle().Which.Cause.Should().Be(MachineWakeCause.Timeout);
    }

    [Fact]
    public async Task A_new_activation_asks_the_wait_at_once_and_commits_nothing_while_it_does_not_hold()
    {
        using var rig = await KernelRig.GrantedAsync(Waits(new Helper()));
        await rig.ActiveAsync();
        var written = Written(rig);
        var checks = Checks(rig);

        await rig.ActiveAsync();

        Checks(rig).Should().Be(checks + 1);
        Written(rig).Should().Be(written);
        rig.Scheduler.Wake!.At.Should().Be(rig.World.Clock.GetUtcNow() + Interval);
    }

    [Fact]
    public async Task A_recheck_wait_entered_right_after_another_is_asked_at_once()
    {
        var helper = new Helper();
        using var rig = await KernelRig.GrantedAsync(Waits(helper, null, ("v", "one"), ("w", "two")));
        var (kernel, _) = await rig.ActiveAsync();
        var checks = Checks(rig);
        var park = rig.Store.Row(rig.ExecutionId).WaitSequence;
        helper.Value = "one";

        var last = await WokenAfterAsync(rig, kernel, Interval);

        last.Should().BeOfType<MachineRunStep.Idle>();
        rig.Store.Row(rig.ExecutionId).WaitSequence.Should().Be(park + 1);
        Checks(rig).Should().Be(checks + 2);
        rig.Scheduler.Wake!.At.Should().Be(rig.World.Clock.GetUtcNow() + Interval);
    }

    [Fact]
    public async Task A_delivery_that_leaves_the_condition_false_commits_nothing_and_one_that_finds_it_true_wakes()
    {
        var helper = new Helper();
        using var rig = await KernelRig.GrantedAsync(Waits(helper));
        var (kernel, _) = await rig.ActiveAsync();
        var written = Written(rig);

        kernel.Deliver(rig.Delivery()).Should().Be(MachineRunSignal.StartStepping);
        (await kernel.SettleAsync()).Last.Should().BeOfType<MachineRunStep.Idle>();

        Written(rig).Should().Be(written);
        helper.Value = "yes";
        kernel.Deliver(rig.Delivery()).Should().Be(MachineRunSignal.StartStepping);
        var ended = (await kernel.SettleAsync()).Last;
        ended.Should().BeOfType<MachineRunStep.Ended>().Which.Row.Outcome.Should().Be(MachineRunOutcome.Completed);
        Written(rig).Commits.Should().Be(written.Commits + 1);
        rig.Observer.Events.OfType<NodeWoke>().Should().ContainSingle().Which.Cause.Should().Be(MachineWakeCause.HelperChange);
    }

    [Fact]
    public async Task A_cancel_during_the_wait_ends_the_run_cancelled()
    {
        using var rig = await KernelRig.GrantedAsync(Waits(new Helper()));
        var (kernel, _) = await rig.ActiveAsync();
        await WokenAfterAsync(rig, kernel, Interval);

        kernel.Cancel().Should().Be(MachineRunSignal.StartStepping);
        var ended = (await kernel.SettleAsync()).Last;

        ended.Should().BeOfType<MachineRunStep.Ended>().Which.Row.Outcome.Should().Be(MachineRunOutcome.Cancelled);
    }
}
