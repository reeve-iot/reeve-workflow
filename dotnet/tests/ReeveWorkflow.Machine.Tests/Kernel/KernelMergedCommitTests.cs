using System.Text.Json;
using System.Text.Json.Nodes;
using AwesomeAssertions;
using ReeveWorkflow.Core.Hosting;
using ReeveWorkflow.Core.Model;
using ReeveWorkflow.Machine.Kernel;
using ReeveWorkflow.Machine.Testing;
using ReeveWorkflow.Machine.Tests.Core;
using static ReeveWorkflow.Machine.Tests.Kernel.KernelWorlds;

namespace ReeveWorkflow.Machine.Tests.Kernel;

public sealed class KernelMergedCommitTests
{
    public enum Blocker
    {
        Debugger,
        Cancel,
        QueuedDelivery,
        HostIneligible,
        BlockUnavailable,
        EligibilityThrows,
    }

    public static TheoryData<string> M4() => [.. M4Programs.Names];

    public static TheoryData<string> Calls() => [.. CallPrograms.Names];

    [Fact]
    public async Task The_result_of_a_leaf_is_committed_together_with_the_start_of_the_next_one()
    {
        using var rig = await KernelRig.GrantedAsync(Chain());

        await rig.RunToEndAsync();

        rig.Store.Commits.Select(StartsALeaf).Should().Equal(true, true, true, false);
        rig.Observer.Events.OfType<NodeStarted>().Should().HaveCount(3);
        rig.Observer.Events.OfType<NodeFinished>().Should().HaveCount(3);
    }

    [Theory]
    [InlineData(Blocker.Debugger)]
    [InlineData(Blocker.Cancel)]
    [InlineData(Blocker.QueuedDelivery)]
    [InlineData(Blocker.HostIneligible)]
    [InlineData(Blocker.BlockUnavailable)]
    [InlineData(Blocker.EligibilityThrows)]
    public async Task The_result_of_a_leaf_is_committed_alone_when_the_next_one_may_not_start_at_once(Blocker blocker)
    {
        using var rig = await KernelRig.GrantedAsync(Chain());
        var kernel = rig.NewKernel();
        await kernel.ActivateAsync(CancellationToken.None);
        rig.Leaves!.BeforeLeaf = (_, _) =>
        {
            Block(rig, kernel, blocker);
            return Task.CompletedTask;
        };

        await kernel.StepAsync(CancellationToken.None);

        rig.Store.Commits.Select(StartsALeaf).Should().Equal(true, false);
        rig.Leaves.Runs.Should().Be(1);
    }

    [Theory]
    [InlineData(1, new[] { true, false })]
    [InlineData(2, new[] { true, true, false })]
    public async Task A_failure_of_a_host_seam_ends_the_chain_so_that_the_host_gets_it(int failingCommit, bool[] starts)
    {
        using var rig = await KernelRig.GrantedAsync(Chain());
        var kernel = rig.NewKernel();
        await kernel.ActivateAsync(CancellationToken.None);
        var failure = new InvalidOperationException("the observer failed");
        rig.Observer.FailAtCommit = failingCommit;
        rig.Observer.Failure = failure;

        var step = await kernel.StepAsync(CancellationToken.None);

        step.Should().BeOfType<MachineRunStep.Continue>();
        step.Failures.Should().Equal([failure]);
        rig.Store.Commits.Select(StartsALeaf).Should().Equal(starts);
    }

    [Fact]
    public async Task A_crash_after_the_merged_commit_leaves_the_next_leaf_started_and_the_result_before_it_recorded()
    {
        using var rig = await KernelRig.GrantedAsync(Chain());
        rig.Observer.CrashAfterCommits = 2;

        (await rig.RunToEndAsync()).End.Should().Be(KernelEnd.Crashed);

        rig.Store.ImageOf(rig.ExecutionId).Pending.Should().BeOfType<RunImageStarted>().Which.Node.ToMachine().ToString().Should().Be("b");
        rig.Store.Batches.SelectMany(batch => batch.Steps).Select(step => step.NodeId).Should().Equal("a");
        rig.Observer.CrashAfterCommits = null;
        (await rig.RunToEndAsync()).Row!.Outcome.Should().Be(MachineRunOutcome.Completed);
    }

    [Fact]
    public async Task A_cancel_that_arrives_during_the_merged_commit_keeps_the_next_leaf_from_running()
    {
        using var rig = await KernelRig.GrantedAsync(Chain());
        var kernel = rig.NewKernel();
        await kernel.ActivateAsync(CancellationToken.None);
        rig.Store.BeforeCommit = _ =>
        {
            if (rig.Store.Commits.Count == 2)
                kernel.Cancel();
            return Task.CompletedTask;
        };

        var (last, _) = await kernel.SettleAsync();

        last.Should().BeOfType<MachineRunStep.Ended>().Which.Row.Outcome.Should().Be(MachineRunOutcome.Cancelled);
        rig.Journal.Should().NotContain("leaf:b");
    }

    [Theory]
    [MemberData(nameof(M4))]
    public async Task An_M4_program_records_what_it_records_with_two_commits_between_leaves(string name) =>
        await AssertSameAsTwoCommitsAsync(M4Programs.Of(name));

    [Theory]
    [MemberData(nameof(Calls))]
    public async Task A_call_program_records_what_it_records_with_two_commits_between_leaves(string name) =>
        await AssertSameAsTwoCommitsAsync(CallPrograms.Of(name));

    private static async Task AssertSameAsTwoCommitsAsync(MachineScenario scenario)
    {
        using var merged = await KernelRig.GrantedAsync(scenario.Create());
        using var apart = await KernelRig.GrantedAsync(scenario.Create());
        var debugged = apart.NewKernel();
        apart.Leaves!.BeforeLeaf = (_, _) =>
        {
            debugged.BeginDebug([], new MachineDebugOptions());
            return Task.CompletedTask;
        };
        var expected = await apart.DriveAsync(debugged);

        var actual = await merged.RunToEndAsync();

        actual.End.Should().Be(expected.End);
        MachineCanonical.Events(merged.Observer.Events).Should().Equal(MachineCanonical.Events(apart.Observer.Events));
        Recorded(merged).Should().Equal(Recorded(apart));
        merged.Store.Commits.Count.Should().BeLessThanOrEqualTo(apart.Store.Commits.Count);
    }

    private static List<string> Recorded(KernelRig rig) =>
    [
        .. rig.Store.Batches.SelectMany(batch => batch.Steps).Select(WithoutIds),
        .. rig.Store.Batches.SelectMany(batch => batch.Entries).Select(WithoutIds),
        .. rig.Store.Batches.Select(batch => batch.Ending).OfType<WorkflowHistoryEnding>().Select(ending => WithoutIds(ending)),
    ];

    private static string WithoutIds<T>(T value)
    {
        var node = (JsonObject)JsonSerializer.SerializeToNode(value)!;
        node.Remove("Id");
        return node.ToJsonString();
    }

    private static bool StartsALeaf(MachineRunCommit commit) =>
        RunImageSerializer.Deserialize(commit.Image).Pending is RunImageStarted;

    private static void Block(KernelRig rig, MachineRunKernel kernel, Blocker blocker)
    {
        switch (blocker)
        {
            case Blocker.Debugger:
                kernel.BeginDebug([], new MachineDebugOptions());
                break;
            case Blocker.Cancel:
                kernel.Cancel();
                break;
            case Blocker.QueuedDelivery:
                kernel.Deliver(rig.Delivery(sequence: 1));
                break;
            case Blocker.HostIneligible:
                rig.Eligibility.Answer = _ => new MachineEligibility.HostIneligible();
                break;
            case Blocker.BlockUnavailable:
                rig.Eligibility.Answer = _ => new MachineEligibility.BlockUnavailable();
                break;
            default:
                rig.Eligibility.Answer = _ => throw new InvalidOperationException("the pool is unreachable");
                break;
        }
    }
}
