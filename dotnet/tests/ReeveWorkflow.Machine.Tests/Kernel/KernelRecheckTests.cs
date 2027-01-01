using AwesomeAssertions;
using Microsoft.Extensions.Time.Testing;
using ReeveWorkflow.Abstractions;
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

        public Action? OnRead { get; set; }

        public bool DirectoryDown { get; set; }

        public ValueTask<IReadOnlyDictionary<HelperPath, NamespacePathCheckAnswer>> CheckAsync(IReadOnlyCollection<HelperPath> paths, CancellationToken cancellationToken) =>
            ValueTask.FromResult<IReadOnlyDictionary<HelperPath, NamespacePathCheckAnswer>>(paths.ToDictionary(path => path, _ => new NamespacePathCheckAnswer(NamespacePathCheck.Yes, "String")));

        public ValueTask<IReadOnlyDictionary<HelperPath, object?>> ReadAsync(IReadOnlyCollection<HelperPath> paths, CancellationToken cancellationToken)
        {
            OnRead?.Invoke();
            return ValueTask.FromResult<IReadOnlyDictionary<HelperPath, object?>>(paths.ToDictionary(path => path, _ => (object?)Value));
        }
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
            helpers: helper, namespaces: [Directory(helper)]));
    }

    private static WorkflowExpressionNamespace Directory(Helper helper) => new("ctx", 1, new NoPaths(),
        (_, _) => helper.DirectoryDown
            ? throw new InvalidOperationException("the directory is down")
            : Task.FromResult<IExpressionNamespaceResolver>(new Quiet()));

    private sealed class NoPaths : IExpressionNamespaceStaticCheck
    {
        public string Namespace => "ctx";

        public NamespacePathCheckAnswer CheckWithKeyType(IReadOnlyList<string> segments) => NamespacePathCheckAnswer.No;
    }

    private sealed class Quiet : IExpressionNamespaceResolver
    {
        public string Namespace => "ctx";

        public ResolveResult Resolve(string[] segments) => ResolveResult.Failed();
    }

    private static MachineWorld Predicated(Helper helper) => Of(WaitWorlds.Chain(
        ["w"], _ => true, (plan, _) => plan.Trigger("w", ["k"], null, new WorkflowWaitCheck("Predicate")),
        definition => CoreWorld.Configure(definition, ("Predicate", "expr:${helper.k} == \"yes\"")), helpers: helper));

    private static MachineRunDelivery Valued(KernelRig rig) =>
        new("k", rig.Store.Row(rig.ExecutionId).WaitSequence, null, new Dictionary<string, object?> { ["value"] = 1L });

    private static int Checks(KernelRig rig) => rig.Journal.Count(entry => entry == $"resume:{MachineDue.RecheckDue}");

    private static (long Revision, int Commits, int Observed, int Batches) Written(KernelRig rig) =>
        (rig.Store.Row(rig.ExecutionId).Revision, rig.Store.Commits.Count, rig.Observer.Commits.Count, rig.Store.Batches.Count);

    private static async Task<MachineRunStep> WokenAfterAsync(KernelRig rig, MachineRunKernel kernel, TimeSpan elapsed)
    {
        ((FakeTimeProvider)rig.World.Clock).Advance(elapsed);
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
        var backstops = rig.Scheduler.BackstopCalls;

        for (var check = 1; check < checks; check++)
        {
            (await WokenAfterAsync(rig, kernel, Interval)).Should().BeOfType<MachineRunStep.Idle>();
            rig.Scheduler.Wake!.At.Should().Be(rig.World.Clock.GetUtcNow() + Interval);
            rig.Scheduler.Wake.Durable.Should().BeFalse();
        }

        rig.Scheduler.BackstopCalls.Should().Be(backstops);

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
        ((FakeTimeProvider)rig.World.Clock).Advance(TimeSpan.FromSeconds(3));
        helper.Value = "one";

        kernel.Deliver(rig.Delivery()).Should().Be(MachineRunSignal.StartStepping);
        var last = (await kernel.SettleAsync()).Last;

        last.Should().BeOfType<MachineRunStep.Idle>();
        rig.Store.Row(rig.ExecutionId).WaitSequence.Should().Be(park + 1);
        Checks(rig).Should().Be(checks + 1);
        rig.Scheduler.Wake!.At.Should().Be(rig.World.Clock.GetUtcNow() + Interval);
    }

    [Fact]
    public async Task A_check_that_takes_time_is_spaced_from_its_start()
    {
        var helper = new Helper();
        using var rig = await KernelRig.GrantedAsync(Waits(helper));
        var (kernel, _) = await rig.ActiveAsync();
        var clock = (FakeTimeProvider)rig.World.Clock;
        helper.OnRead = () => clock.Advance(TimeSpan.FromSeconds(3));

        await WokenAfterAsync(rig, kernel, Interval);

        rig.Scheduler.Wake!.At.Should().Be(T + Interval + Interval);
    }

    [Fact]
    public async Task A_check_whose_lookup_failed_is_asked_again_one_interval_later()
    {
        var helper = new Helper();
        using var rig = await KernelRig.GrantedAsync(Waits(helper));
        var (kernel, _) = await rig.ActiveAsync();
        var written = Written(rig);
        var checks = Checks(rig);
        helper.DirectoryDown = true;

        (await WokenAfterAsync(rig, kernel, Interval)).Should().BeOfType<MachineRunStep.Idle>();

        Written(rig).Should().Be(written);
        rig.Scheduler.Wake!.At.Should().Be(rig.World.Clock.GetUtcNow() + Interval);
        helper.DirectoryDown = false;
        helper.Value = "yes";
        (await WokenAfterAsync(rig, kernel, Interval)).Should().BeOfType<MachineRunStep.Ended>().Which.Row.Outcome.Should().Be(MachineRunOutcome.Completed);
        Checks(rig).Should().Be(checks + 2);
    }

    [Fact]
    public async Task A_check_that_does_not_hold_after_a_place_was_refused_waits_one_interval()
    {
        var helper = new Helper();
        using var rig = await KernelRig.GrantedAsync(Waits(helper, null, ("v", "one"), ("w", "two")));
        var (kernel, _) = await rig.ActiveAsync();
        rig.Store.Script = commit => commit.Target is MachineRunTarget.Running ? new MachineRunCommitResult.PlaceTaken(rig.Store.Row(rig.ExecutionId)) : null;
        helper.Value = "one";
        (await WokenAfterAsync(rig, kernel, Interval)).Should().BeOfType<MachineRunStep.Idle>();
        var written = Written(rig);
        helper.Value = "no";

        (await WokenAfterAsync(rig, kernel, rig.Options.RetryInterval)).Should().BeOfType<MachineRunStep.Idle>();

        Written(rig).Should().Be(written);
        rig.Scheduler.Wake!.At.Should().Be(rig.World.Clock.GetUtcNow() + Interval);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_wake_that_was_stored_but_not_answered_loses_the_run_though_the_condition_no_longer_holds(bool delivered)
    {
        var helper = new Helper();
        using var rig = await KernelRig.GrantedAsync(delivered ? Predicated(helper) : Waits(helper));
        var (kernel, _) = await rig.ActiveAsync();
        helper.Value = "yes";
        rig.Store.LostAnswer = _ => new KernelCrash();
        await WakeAsync(rig, kernel, delivered).Should().ThrowAsync<KernelCrash>();
        rig.Store.LostAnswer = null;
        helper.Value = "no";
        var written = Written(rig);

        kernel.Wake();
        var last = (await kernel.SettleAsync()).Last;

        var lost = last.Should().BeOfType<MachineRunStep.Lost>().Which;
        lost.Current.Should().Be(rig.Store.Row(rig.ExecutionId));
        lost.Current!.State.Should().Be(MachineRunState.Finished);
        Written(rig).Should().Be(written);
    }

    [Fact]
    public async Task A_read_that_fails_after_a_lost_answer_is_made_again_at_the_next_step()
    {
        var helper = new Helper();
        using var rig = await KernelRig.GrantedAsync(Waits(helper));
        var (kernel, _) = await rig.ActiveAsync();
        helper.Value = "yes";
        rig.Store.LostAnswer = _ => new KernelCrash();
        await WakeAsync(rig, kernel, false).Should().ThrowAsync<KernelCrash>();
        rig.Store.LostAnswer = null;
        rig.Store.FindFault = new InvalidOperationException("the store is down");
        var written = Written(rig);
        var finds = rig.Store.Finds;

        kernel.Wake();
        await kernel.Invoking(k => k.SettleAsync()).Should().ThrowAsync<InvalidOperationException>();
        rig.Store.FindFault = null;
        kernel.Wake();
        var last = (await kernel.SettleAsync()).Last;

        var lost = last.Should().BeOfType<MachineRunStep.Lost>().Which;
        rig.Store.Finds.Should().Be(finds + 2);
        lost.Current.Should().Be(rig.Store.Row(rig.ExecutionId));
        Written(rig).Should().Be(written);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_wake_that_was_not_stored_goes_on_waiting_after_one_read(bool delivered)
    {
        var helper = new Helper();
        using var rig = await KernelRig.GrantedAsync(delivered ? Predicated(helper) : Waits(helper));
        var (kernel, _) = await rig.ActiveAsync();
        helper.Value = "yes";
        rig.Store.BeforeCommit = _ => throw new KernelCrash();
        await WakeAsync(rig, kernel, delivered).Should().ThrowAsync<KernelCrash>();
        rig.Store.BeforeCommit = null;
        helper.Value = "no";
        var finds = rig.Store.Finds;

        kernel.Wake();
        (await kernel.SettleAsync()).Last.Should().BeOfType<MachineRunStep.Idle>();
        kernel.Wake();
        (await kernel.SettleAsync()).Last.Should().BeOfType<MachineRunStep.Idle>();

        rig.Store.Finds.Should().Be(finds + 1);
        rig.Store.Row(rig.ExecutionId).State.Should().Be(MachineRunState.Parked);
    }

    private static Func<Task> WakeAsync(KernelRig rig, MachineRunKernel kernel, bool delivered)
    {
        if (delivered)
            kernel.Deliver(Valued(rig));
        else
        {
            ((FakeTimeProvider)rig.World.Clock).Advance(Interval);
            kernel.Wake();
        }

        return async () => await kernel.SettleAsync();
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
