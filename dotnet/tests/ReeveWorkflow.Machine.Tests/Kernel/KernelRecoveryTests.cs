using AwesomeAssertions;
using ReeveWorkflow.Core.Execution;
using ReeveWorkflow.Core.Hosting;
using ReeveWorkflow.Machine.Testing;
using ReeveWorkflow.Machine.Tests.Core;

namespace ReeveWorkflow.Machine.Tests.Kernel;

public sealed class KernelRecoveryTests
{
    public static TheoryData<string> M4() => [.. M4Programs.Names];

    public static TheoryData<string> Calls() => [.. CallPrograms.Names];

    public static TheoryData<string> Waits() => WaitProgramTests.AllNames();

    [Theory]
    [MemberData(nameof(M4))]
    public async Task A_kernel_dropped_after_any_commit_of_an_M4_program_is_replaced_by_one_that_finishes_the_run(string name) =>
        await AssertEveryCutAsync(M4Programs.Of(name));

    [Theory]
    [MemberData(nameof(Calls))]
    public async Task A_kernel_dropped_after_any_commit_of_a_call_program_is_replaced_by_one_that_finishes_the_run(string name) =>
        await AssertEveryCutAsync(CallPrograms.Of(name));

    [Theory]
    [MemberData(nameof(Waits))]
    public async Task A_kernel_dropped_after_any_commit_of_a_wait_program_is_replaced_by_one_that_finishes_the_run(string name) =>
        await AssertEveryCutAsync(WaitProgramTests.ScenarioOf(name));

    private static async Task AssertEveryCutAsync(MachineScenario scenario)
    {
        using var continuous = await KernelRig.GrantedAsync(scenario.Create());
        (await continuous.RunToEndAsync()).End.Should().Be(KernelEnd.Ended);
        var expected = continuous.Started.Events.Concat(continuous.Observer.Events).ToList();
        var finalImage = MachineCanonical.Image(continuous.Store.ImageOf(continuous.ExecutionId));
        var commits = continuous.Observer.Commits.Count;

        for (var cut = 1; cut < commits; cut++)
        {
            using var rig = await KernelRig.GrantedAsync(scenario.Create());
            rig.Observer.CrashAfterCommits = cut;
            (await rig.RunToEndAsync()).End.Should().Be(KernelEnd.Crashed, $"cut {cut}");
            rig.Observer.CrashAfterCommits = null;
            var atCut = rig.Store.ImageOf(rig.ExecutionId);
            await AssertScheduledAsync(rig, atCut, cut);
            var cumulative = rig.Started.Events.Count + rig.Observer.Events.Count();
            var cutAt = rig.World.Clock.GetUtcNow();

            var resumed = await rig.RunToEndAsync();

            resumed.End.Should().Be(KernelEnd.Ended, $"cut {cut}");
            var actual = MachineCanonical.Events(rig.Started.Events.Concat(rig.Observer.Events));
            if (atCut.Pending is not RunImageStarted pending)
            {
                Same(actual, MachineCanonical.Events(expected), $"cut {cut}");
                MachineCanonical.Image(rig.Store.ImageOf(rig.ExecutionId)).Should().Be(finalImage, $"cut {cut}");
                continue;
            }

            AssertCrashInTheLeaf(rig, scenario, expected, actual, cumulative, pending, atCut, cutAt, cut);
        }
    }

    private static async Task AssertScheduledAsync(KernelRig rig, RunImage atCut, int cut)
    {
        var row = rig.Store.Row(rig.ExecutionId);
        if (row.State == MachineRunState.Finished)
            return;
        if (row is { State: MachineRunState.Running, WaitSequence: 0 })
        {
            var actions = await rig.Workflow.ReconcileAsync(CancellationToken.None);
            actions.Run.Should().Contain(run => run.ExecutionId == rig.ExecutionId, $"cut {cut}: the workflow's backstop brings back a run that never parked");
            actions.Backstop.Should().BeTrue();
            return;
        }

        var parkedWithoutTimeout = atCut.Pending is RunImageWaiting { Spec: RunImageWaitTrigger { Timeout: null } };
        if (parkedWithoutTimeout)
            return;
        (rig.Scheduler.Backstop || rig.Scheduler.Wake is not null).Should().BeTrue($"cut {cut}: an unfinished run needs a backstop or a wake");
    }

    private static void Same(IReadOnlyList<string> actual, IReadOnlyList<string> expected, string because)
    {
        var at = Enumerable.Range(0, Math.Min(actual.Count, expected.Count)).FirstOrDefault(i => actual[i] != expected[i], -1);
        if (at < 0 && actual.Count == expected.Count)
            return;
        at = at < 0 ? Math.Min(actual.Count, expected.Count) : at;
        Assert.Fail($"{because}: events differ at {at} ({actual.Count} actual, {expected.Count} expected)\n actual:   {(at < actual.Count ? actual[at] : "<none>")}\n expected: {(at < expected.Count ? expected[at] : "<none>")}");
    }

    private static void AssertCrashInTheLeaf(
        KernelRig rig, MachineScenario scenario, List<MachineEvent> expected, IReadOnlyList<string> actual, int cumulative, RunImageStarted pending, RunImage atCut, DateTimeOffset cutAt, int cut)
    {
        var process = scenario.Create().BootForResume();
        var leaf = process.Program.LeafOf(pending.Node.ToMachine())!;
        if (process.Policy.IsIdempotent(leaf))
        {
            var started = expected.Take(cumulative).OfType<NodeStarted>().Last();
            var node = MachineInstancePaths.Of(atCut.Frames, pending.Node.ToMachine());
            var firstVisit = expected.Skip(cumulative).FirstOrDefault(
                later => later is NodeStarted { RetryAttempt: 0, Recovered: false } again && again.Node == node || later is NodeFinished finishedAgain && finishedAgain.Node == node);
            var adjusted = firstVisit is not NodeFinished;
            var tail = expected.Skip(cumulative).Select(later =>
            {
                if (adjusted || later is not NodeFinished finished || finished.Node != node)
                    return later;
                adjusted = true;
                return finished with { StartedAt = cutAt, DurationMs = (long)(finished.EndedAt - cutAt).TotalMilliseconds };
            });
            var recovered = expected.Take(cumulative).Append(started with { Recovered = true }).Concat(tail);
            Same(actual, MachineCanonical.Events(recovered), $"cut {cut}: one recovered start follows the crashed one");
            return;
        }

        var image = rig.Store.ImageOf(rig.ExecutionId);
        image.Ending!.Failure!.Code.Should().Be(MachineRunReasons.NotIdempotent, $"cut {cut}");
        rig.Observer.Events.Skip(cumulative - rig.Started.Events.Count).OfType<NodeStarted>().Should().BeEmpty($"cut {cut}: a leaf that is not idempotent does not run again");
    }
}
