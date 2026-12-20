using AwesomeAssertions;
using Microsoft.Extensions.Time.Testing;
using ReeveWorkflow.Core.Compilation;
using ReeveWorkflow.Core.Model;
using ReeveWorkflow.Machine.Tests.Support;
using ReeveWorkflow.Machine.Testing;
using ReeveWorkflow.Machine.Tests.Leaf;
using static ReeveWorkflow.Core.Tests.Compilation.CompilerTestGraphs;

namespace ReeveWorkflow.Machine.Tests.Core;

public sealed class MachineWaitCallTests
{
    private static readonly DateTimeOffset T = CoreWorld.Start;

    internal static CoreWorld CallWorld(TimeSpan? work)
    {
        var clock = new FakeTimeProvider(T);
        var state = new RecordingLedger();
        var plan = new WaitPlan().Trigger("w", ["k"]);
        var blocks = LeafWorld.BlocksWith(new RecordingBlock(state, true, false, ScriptBlock.Id, "Script"), new WaitBlock(state, plan, clock));
        var working = Node("t", ScriptBlock.Id);
        CoreWorld.Configure(working, ("timeoutSeconds", 100));
        var callee = ReeveWorkflow.Machine.Testing.MachineCompiledWorkflow.Compile(
            Graph(
                [StartNode(), Node("w", WaitBlock.DefaultTypeId), working, Node("out", WorkflowGraphHelpers.WorkflowOutputBlockTypeId)],
                [Edge("e0", "start", "w", ("Name", "In")), Edge("e1", "w", "t", ("Out", "In")), Edge("o", "t", "out", ("Out", "Result"))]),
            new CatalogueBlockShapeSource(blocks), CallPrograms.Sig, null, null, CallPrograms.A, CallPrograms.VersionOf(CallPrograms.A));
        var world = CoreWorld.Custom(
            CallPrograms.Root(CallPrograms.Call("call", CallPrograms.A)), CallPrograms.Sig, state, [new WaitBlock(state, plan, clock)], clock: clock, callees: [callee]);
        if (work is { } duration)
        {
            state.Behaviours["t"] = async call =>
            {
                var done = new TaskCompletionSource();
                using var timer = world.World.Time.CreateTimer(_ => done.TrySetResult(), null, duration, Timeout.InfiniteTimeSpan);
                using var registration = call.Token.Register(() => done.TrySetCanceled(call.Token));
                await done.Task.ConfigureAwait(false);
                return RecordingBlock.Default(call);
            };
        }

        return world;
    }

    private static IReadOnlyList<MachineDelivery> After(TimeSpan span) => [new MachineDelivery(T.Add(span), "k")];

    [Fact]
    public async Task A_wait_inside_a_called_workflow_resumes_from_every_cut_in_both_modes()
    {
        var scenario = new MachineScenario("call: a wait inside a callee", () => CallWorld(null).World.WithStart(CallWorld(null).Begin()).WithDeliveries(After(TimeSpan.FromHours(1))));

        var pumped = await MachineHarness.CutAnywhereAsync(scenario);
        var awaited = await MachineHarness.CutAnywhereAsync(new MachineScenario(scenario.Name, () => scenario.Create().WithLeafMode(MachineLeafMode.Awaited)));

        pumped.Cuts.Should().BeGreaterThan(5);
        awaited.Cuts.Should().Be(pumped.Cuts);
    }

    [Fact]
    public async Task The_call_window_of_30_seconds_does_not_run_while_the_callee_waits_and_starts_again_at_the_wake()
    {
        var world = CallWorld(TimeSpan.FromSeconds(20));

        var run = await new MachineReferenceDriver(world.World.WithStart(world.Begin()).WithDeliveries(After(TimeSpan.FromHours(1)))).RunAsync();

        run.Outcome.Should().BeOfType<MachineOutcome.Completed>("a wait of an hour does not fail the call's 30 s, and 20 s of work after the wake fit its new window");
    }

    [Fact]
    public async Task A_callee_that_works_longer_than_the_call_window_after_the_wake_fails_the_call_where_1x_has_no_window_after_a_park()
    {
        var world = CallWorld(TimeSpan.FromSeconds(40));

        var run = await new MachineReferenceDriver(world.World.WithStart(world.Begin()).WithDeliveries(After(TimeSpan.FromHours(1)))).RunAsync();

        var failure = run.Outcome.Should().BeOfType<MachineOutcome.Failed>().Subject.Failure;
        failure.Message.Should().Contain("'00:00:30'");
        run.Events.OfType<NodeFinished>().Last().At.Should().Be(T.AddHours(1).AddSeconds(30));
    }

    [Fact]
    public async Task A_called_workflow_that_waits_parks_its_caller_on_the_real_engine_and_resumes_when_the_waker_wakes_it()
    {
        var world = CallWorld(null);
        var engine = MachineOneXEngine.Create(world.Root, world.World.NewBlocks(), world.World.Tracking);

        await engine.StartAsync(new Dictionary<string, object?> { ["Name"] = "n" });

        engine.Failure.Should().BeNull(engine.Describe());
        engine.Journal.Opened.Should().HaveCount(2, engine.Describe());
        engine.Suspensions.Rows.Select(row => row.Kind).Should().BeEquivalentTo(
            [ReeveWorkflow.Core.Model.WorkflowSuspensionKind.WaitForTrigger, ReeveWorkflow.Core.Model.WorkflowSuspensionKind.SubWorkflow], engine.Describe());
        var child = engine.Suspensions.Rows.Single(row => row.Kind == ReeveWorkflow.Core.Model.WorkflowSuspensionKind.WaitForTrigger).ExecutionLogId;
        world.World.Clock.Advance(TimeSpan.FromHours(1));
        (await engine.WakeAsync(new ReeveWorkflow.Core.Hosting.WorkflowSuspensionWake
        {
            Reason = ReeveWorkflow.Core.Hosting.WorkflowSuspensionWakeReasons.Trigger, ExecutionLogId = child,
        })).Should().Be(1, engine.Describe());
        await engine.PassAsync();

        engine.Journal.Opened.Select(run => run.Status).Should().OnlyContain(status => status == ReeveWorkflow.Core.Model.WorkflowExecutionStatus.Succeeded, engine.Describe());
    }

    private static readonly System.Text.RegularExpressions.Regex ChildDebug = new(@"^[^|]+\|Debug\|(Executing block '.*'|Block '.*' completed with \d+ outputs\.)$");

    private static IReadOnlyList<string> OneXParent(IEnumerable<string> steps)
    {
        var list = steps.ToList();
        for (var index = 0; index + 1 < list.Count; index++)
        {
            if (list[index].Split('|') is { Length: > 2 } first && first[1] == "SubWorkflow" && list[index + 1].StartsWith(first[0] + "|SubWorkflow|", StringComparison.Ordinal))
            {
                list.RemoveAt(index);
                index--;
            }
        }

        return list;
    }

    private static IReadOnlyList<string> Masked(IEnumerable<string> steps) =>
        [.. steps.Select(step =>
        {
            var fields = step.Split('|');
            return fields.Length > 2 && (fields[1] is "wait" or "SubWorkflow") && fields[2] == "Succeeded" ? step[..step.LastIndexOf('|')] + "|<woken>" : step;
        })];

    [Fact]
    public async Task A_wait_inside_a_called_workflow_agrees_with_the_real_engine_for_the_caller_and_the_callee()
    {
        var machineWorld = CallWorld(null);
        var driven = await new MachineReferenceDriver(machineWorld.World.WithStart(machineWorld.Begin()).WithDeliveries(After(TimeSpan.FromHours(1)))).RunAsync();
        var oneXWorld = CallWorld(null);
        var engine = MachineOneXEngine.Create(oneXWorld.Root, oneXWorld.World.NewBlocks(), oneXWorld.World.Tracking);
        await engine.StartAsync(new Dictionary<string, object?> { ["Name"] = "n" });
        var child = engine.Suspensions.Rows.Single(row => row.Kind == ReeveWorkflow.Core.Model.WorkflowSuspensionKind.WaitForTrigger).ExecutionLogId;
        oneXWorld.World.Clock.Advance(TimeSpan.FromHours(1));
        await engine.WakeAsync(new ReeveWorkflow.Core.Hosting.WorkflowSuspensionWake
        {
            Reason = ReeveWorkflow.Core.Hosting.WorkflowSuspensionWakeReasons.Trigger, ExecutionLogId = child,
        });
        await engine.PassAsync();

        var (root, calls) = MachineCallHistory.Project(driven.Events, 1);
        var parentRun = engine.Journal.Opened.Single(run => run.WorkflowId == oneXWorld.Root.WorkflowId);
        var childRun = engine.Journal.Opened.Single(run => run.WorkflowId != oneXWorld.Root.WorkflowId);
        MachineOneXAttempt Of(WorkflowExecutionLog run)
        {
            var segments = engine.Journal.DetailsOf(run.Id);
            return new MachineOneXAttempt(1, [.. segments.SelectMany(segment => segment.Steps)], [.. segments.SelectMany(segment => segment.Log)], null, null);
        }

        driven.Outcome.Should().BeOfType<MachineOutcome.Completed>();
        engine.Journal.Opened.Select(run => run.Status).Should().OnlyContain(status => status == WorkflowExecutionStatus.Succeeded, engine.Describe());
        Masked(MachineHistory.Steps(root, 1)).Should().Equal(Masked(OneXParent(MachineHistory.Steps(Of(parentRun)))), "the caller's steps");
        MachineHistory.Log(root, 1).Should().Equal(
            MachineHistory.Log(Of(parentRun)).Where(line => !line.EndsWith("Block 'Run Sub-Workflow' requested suspension.", StringComparison.Ordinal)), "the caller's log");
        Masked(MachineHistory.Steps(calls[0].Events, 1)).Should().Equal(Masked(MachineHistory.Steps(Of(childRun))), "the callee's steps");
        MachineHistory.Log(calls[0].Events, 1).Should().Equal(MachineHistory.Log(Of(childRun)).Where(line => !ChildDebug.IsMatch(line)), "the callee's log");
    }

    private static readonly WorkflowRetryPolicy ThreeAttempts = new() { MaxAttempts = 3, InitialDelayMs = 1000 };

    private static IReadOnlyList<MachineDelivery> FaultAfterAnHour() =>
        [new MachineDelivery(T.AddHours(1), "k", new Dictionary<string, object?> { ["data"] = "fault" })];

    [Fact]
    public async Task A_faulted_wake_inside_a_called_workflow_with_a_run_retry_resumes_from_every_cut_in_both_modes()
    {
        var scenario = new MachineScenario(
            "call: a faulted wake inside a callee with a run retry",
            () => CallWorld(null) is var world ? world.World.WithStart(world.Begin(retry: ThreeAttempts)).WithDeliveries(FaultAfterAnHour()) : throw new InvalidOperationException());

        var pumped = await MachineHarness.CutAnywhereAsync(scenario);
        var awaited = await MachineHarness.CutAnywhereAsync(new MachineScenario(scenario.Name, () => scenario.Create().WithLeafMode(MachineLeafMode.Awaited)));

        pumped.Cuts.Should().BeGreaterThan(5);
        awaited.Cuts.Should().Be(pumped.Cuts);
    }

    [Fact]
    public async Task A_faulted_wake_inside_a_called_workflow_fails_the_call_on_every_attempt_as_the_real_engine_does_without_running_or_parking_the_callee_again()
    {
        var (machineWorld, driven, parentSegments, childSegments) = await FaultedWakeInACalleeAsync();

        driven.Outcome.Should().BeOfType<MachineOutcome.Failed>();
        machineWorld.State.CallsOf("w").Should().Be(1, "the callee's block never runs again");
        driven.Events.OfType<NodeWaiting>().Should().ContainSingle("the callee never parks again");
        parentSegments.Should().HaveCount(4, "1.x parks the caller once and runs its resumed segment three times");
        foreach (var attempt in new[] { 1, 2, 3 })
        {
            var (root, _) = MachineCallHistory.Project(driven.Events, attempt);
            MachineHistory.Steps(root, attempt).Where(line => line.StartsWith("call|", StringComparison.Ordinal))
                .Should().Equal(MachineHistory.Steps(Segment(parentSegments[attempt])), $"the caller's step on attempt {attempt}");
            MachineHistory.Log(root, attempt).Where(line => line.StartsWith("call|", StringComparison.Ordinal))
                .Should().Equal(MachineHistory.Log(Segment(parentSegments[attempt])), $"the caller's log on attempt {attempt}");
        }

        var (_, calls) = MachineCallHistory.Project(driven.Events, 1);
        MachineHistory.Steps(calls[0].Events, 1).Should().Equal(MachineHistory.Steps(Segment(childSegments[^1])), "the callee's faulted step on the first attempt");
    }

    private const string CalleeReplay = "callee-replay-records-the-callee-step";

    private const string CalleeFaultStep =
        """w|wait|Failed|Block 'wait' could not build its resumed outputs: the test block cannot build its outputs|{"blockTypeId":"wait","caughtBy":null,"message":"Block \u0027wait\u0027 could not build its resumed outputs: the test block cannot build its outputs","nodeId":"w","policy":"FailWorkflow","type":"WorkflowResumedFaultException"}|{"In":"n"}|-""";

    private const string CalleeFaultLog =
        "w|Error|Block 'Wait' failed with error (FailWorkflow policy): Block 'wait' could not build its resumed outputs: the test block cannot build its outputs";

    [Fact]
    public async Task A_faulted_wake_inside_a_called_workflow_records_the_callee_step_again_on_every_later_attempt_where_1x_records_it_once()
    {
        var (_, driven, _, childSegments) = await FaultedWakeInACalleeAsync();
        static bool OfTheCalleeLeaf(string line) => line.StartsWith("w|", StringComparison.Ordinal);
        var machineSteps = new[] { 2, 3 }.SelectMany(attempt => MachineHistory.Steps(driven.Events, attempt).Where(OfTheCalleeLeaf)).ToList();
        var machineLog = new[] { 2, 3 }.SelectMany(attempt => MachineHistory.Log(driven.Events, attempt).Where(OfTheCalleeLeaf)).ToList();
        var oneXSteps = MachineHistory.Steps(Segment(childSegments[^1])).Where(OfTheCalleeLeaf).ToList();
        var oneXLog = childSegments.SelectMany(segment => MachineHistory.Log(Segment(segment)))
            .Where(line => OfTheCalleeLeaf(line) && line.StartsWith("w|Error|", StringComparison.Ordinal)).ToList();

        machineSteps.Should().Equal([CalleeFaultStep, CalleeFaultStep], $"{CalleeReplay}: the machine's steps for the callee's 'w' on attempts 2 and 3");
        machineLog.Should().Equal([CalleeFaultLog, CalleeFaultLog], $"{CalleeReplay}: the machine's log for the callee's 'w' on attempts 2 and 3");
        oneXSteps.Should().Equal([CalleeFaultStep], $"{CalleeReplay}: the 1.x step for the child's 'w', in its one resumed segment");
        oneXLog.Should().Equal([CalleeFaultLog], $"{CalleeReplay}: the 1.x error log for the child's 'w', over all its segments");
        machineSteps.Should().NotEqual(oneXSteps, "an intended difference shows a difference");
        machineLog.Should().NotEqual(oneXLog, "an intended difference shows a difference");
    }

    private static MachineOneXAttempt Segment((IReadOnlyList<WorkflowExecutionLogEntry> Log, IReadOnlyList<WorkflowExecutionStep> Steps) segment) =>
        new(1, [.. segment.Steps], [.. segment.Log], null, null);

    private static async Task<(CoreWorld MachineWorld, MachineDriveResult Driven,
        IReadOnlyList<(IReadOnlyList<WorkflowExecutionLogEntry> Log, IReadOnlyList<WorkflowExecutionStep> Steps)> ParentSegments,
        IReadOnlyList<(IReadOnlyList<WorkflowExecutionLogEntry> Log, IReadOnlyList<WorkflowExecutionStep> Steps)> ChildSegments)> FaultedWakeInACalleeAsync()
    {
        var machineWorld = CallWorld(null);
        var driven = await new MachineReferenceDriver(machineWorld.World.WithStart(machineWorld.Begin(retry: ThreeAttempts)).WithDeliveries(FaultAfterAnHour())).RunAsync();
        var oneXWorld = CallWorld(null);
        var engine = MachineOneXEngine.Create(oneXWorld.Root, oneXWorld.World.NewBlocks(), oneXWorld.World.Tracking,
            runRetryJson: System.Text.Json.JsonSerializer.Serialize(ThreeAttempts, CoreJson.Info<WorkflowRetryPolicy>(WorkflowGraphHelpers.JsonOptions)));
        var started = engine.StartAsync(new Dictionary<string, object?> { ["Name"] = "n" });
        await engine.PumpAsync(started);
        await started;
        var child = engine.Suspensions.Rows.Single(row => row.Kind == WorkflowSuspensionKind.WaitForTrigger).ExecutionLogId;
        oneXWorld.World.Clock.Advance(TimeSpan.FromHours(1));
        var waking = engine.WakeAsync(new ReeveWorkflow.Core.Hosting.WorkflowSuspensionWake
        {
            Reason = ReeveWorkflow.Core.Hosting.WorkflowSuspensionWakeReasons.Trigger, ExecutionLogId = child, Data = new Dictionary<string, object?> { ["data"] = "fault" },
        });
        await engine.PumpAsync(waking);
        await waking;
        var pass = engine.PassAsync();
        await engine.PumpAsync(pass);
        await pass;
        var parentSegments = engine.Journal.DetailsOf(engine.Journal.Opened.Single(run => run.WorkflowId == oneXWorld.Root.WorkflowId).Id);
        var childSegments = engine.Journal.DetailsOf(engine.Journal.Opened.Single(run => run.WorkflowId != oneXWorld.Root.WorkflowId).Id);
        return (machineWorld, driven, parentSegments, childSegments);
    }

    [Fact]
    public async Task The_same_callee_that_works_40_seconds_after_the_wake_completes_on_1x_because_a_parked_child_has_no_call_window()
    {
        var world = CallWorld(null);
        var engine = MachineOneXEngine.Create(world.Root, world.World.NewBlocks(), world.World.Tracking);
        world.State.Behaviours["t"] = async call =>
        {
            var done = new TaskCompletionSource();
            using var timer = engine.Clock.CreateTimer(_ => done.TrySetResult(), null, TimeSpan.FromSeconds(40), Timeout.InfiniteTimeSpan);
            using var registration = call.Token.Register(() => done.TrySetCanceled(call.Token));
            await done.Task.ConfigureAwait(false);
            return RecordingBlock.Default(call);
        };
        await engine.StartAsync(new Dictionary<string, object?> { ["Name"] = "n" });
        var child = engine.Suspensions.Rows.Single(row => row.Kind == ReeveWorkflow.Core.Model.WorkflowSuspensionKind.WaitForTrigger).ExecutionLogId;
        world.World.Clock.Advance(TimeSpan.FromHours(1));

        var waking = engine.WakeAsync(new ReeveWorkflow.Core.Hosting.WorkflowSuspensionWake
        {
            Reason = ReeveWorkflow.Core.Hosting.WorkflowSuspensionWakeReasons.Trigger, ExecutionLogId = child,
        });
        await engine.PumpAsync(waking);
        await waking;
        var pass = engine.PassAsync();
        await engine.PumpAsync(pass);
        await pass;

        engine.Journal.Opened.Select(run => run.Status).Should().OnlyContain(status => status == ReeveWorkflow.Core.Model.WorkflowExecutionStatus.Succeeded, engine.Describe());
    }
}
