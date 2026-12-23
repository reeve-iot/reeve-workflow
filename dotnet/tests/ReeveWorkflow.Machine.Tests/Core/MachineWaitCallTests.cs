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
    public async Task A_callee_that_works_longer_than_the_call_window_after_the_wake_fails_the_call()
    {
        var world = CallWorld(TimeSpan.FromSeconds(40));

        var run = await new MachineReferenceDriver(world.World.WithStart(world.Begin()).WithDeliveries(After(TimeSpan.FromHours(1)))).RunAsync();

        var failure = run.Outcome.Should().BeOfType<MachineOutcome.Failed>().Subject.Failure;
        failure.Message.Should().Contain("'00:00:30'");
        run.Events.OfType<NodeFinished>().Last().At.Should().Be(T.AddHours(1).AddSeconds(30));
    }

    [Fact]
    public async Task A_wait_inside_a_called_workflow_records_the_caller_and_the_callee_once()
    {
        var world = CallWorld(null);

        var driven = await new MachineReferenceDriver(world.World.WithStart(world.Begin()).WithDeliveries(After(TimeSpan.FromHours(1)))).RunAsync();

        driven.Outcome.Should().BeOfType<MachineOutcome.Completed>();
        var (root, calls) = MachineCallHistory.Project(driven.Events, 1);
        MachineHistory.Steps(root, 1).Should().Equal(
            """call|SubWorkflow|Succeeded||-|{"Name":"n","WorkflowId":"aaaaaaaa-0000-0000-0000-00000000000a"}|{"Result":"t(w(satisfied))"}""");
        MachineHistory.Log(root, 1).Should().BeEmpty();
        MachineHistory.Steps(calls[0].Events, 1).Should().Equal(
            """w|wait|Succeeded||-|{"In":"n"}|{"Data":"","Out":"w(satisfied)","Outcome":"satisfied"}""",
            """t|script|Succeeded||-|{"In":"w(satisfied)"}|{"Extra":"x","Out":"t(w(satisfied))"}""");
        MachineHistory.Log(calls[0].Events, 1).Should().Equal(
            """w|Info|Block 'Wait' requested suspension.""");
    }

    private static readonly WorkflowRetryPolicy ThreeAttempts = new() { MaxAttempts = 3, InitialDelayMs = 1000 };

    private static IReadOnlyList<MachineDelivery> FaultAfterAnHour() =>
        [new MachineDelivery(T.AddHours(1), "k", new Dictionary<string, object?> { ["data"] = "fault" })];

    [Fact]
    public async Task A_faulted_wake_inside_a_called_workflow_with_a_run_retry_resumes_from_every_cut_in_both_modes()
    {
        var scenario = FaultedWakeInACallee();

        var pumped = await MachineHarness.CutAnywhereAsync(scenario);
        var awaited = await MachineHarness.CutAnywhereAsync(new MachineScenario(scenario.Name, () => scenario.Create().WithLeafMode(MachineLeafMode.Awaited)));

        pumped.Cuts.Should().BeGreaterThan(5);
        awaited.Cuts.Should().Be(pumped.Cuts);
    }

    internal static MachineScenario FaultedWakeInACallee() => new("call: a faulted wake inside a callee with a run retry", () =>
    {
        var world = CallWorld(null);
        return world.World.WithStart(world.Begin(retry: ThreeAttempts)).WithDeliveries(FaultAfterAnHour());
    });

    private const string CalleeFaultMessage = "Block 'wait' could not build its resumed outputs: the test block cannot build its outputs";

    private static string CalleeFaultStep(int second) =>
        $$"""w|wait|Failed|Block 'wait' could not build its resumed outputs: the test block cannot build its outputs|{"blockTypeId":"wait","caughtBy":null,"message":"Block \u0027wait\u0027 could not build its resumed outputs: the test block cannot build its outputs","nodeId":"w","policy":"FailWorkflow","timestampUtc":"2026-12-17T11:30:0{{second}}\u002B00:00","type":"WorkflowResumedFaultException"}|{"In":"n"}|-""";

    private static string CallerFaultStep(int second) =>
        $$"""call|SubWorkflow|Failed|Block 'wait' could not build its resumed outputs: the test block cannot build its outputs|{"blockTypeId":"SubWorkflow","caughtBy":null,"message":"Block \u0027wait\u0027 could not build its resumed outputs: the test block cannot build its outputs","nodeId":"call","policy":"FailWorkflow","timestampUtc":"2026-12-17T11:30:0{{second}}\u002B00:00","type":"WorkflowNodeExecutionException"}|{"Name":"n","WorkflowId":"aaaaaaaa-0000-0000-0000-00000000000a"}|-""";

    private const string CalleeFaultLog = "w|Error|Block 'Wait' failed with error (FailWorkflow policy): " + CalleeFaultMessage;

    private const string CallerFaultLog = "call|Error|Block 'Run Sub-Workflow' failed with error (FailWorkflow policy): " + CalleeFaultMessage;

    [Fact]
    public async Task A_faulted_wake_inside_a_called_workflow_fails_the_call_on_every_attempt_without_running_or_parking_the_callee_again()
    {
        var world = CallWorld(null);

        var driven = await new MachineReferenceDriver(world.World.WithStart(world.Begin(retry: ThreeAttempts)).WithDeliveries(FaultAfterAnHour())).RunAsync();

        driven.Outcome.Should().BeOfType<MachineOutcome.Failed>();
        world.State.CallsOf("w").Should().Be(1, "the callee's block never runs again");
        driven.Events.OfType<NodeWaiting>().Should().ContainSingle("the callee never parks again");
        var (first, calls) = MachineCallHistory.Project(driven.Events, 1);
        MachineHistory.Steps(first, 1).Should().Equal(CallerFaultStep(0));
        MachineHistory.Log(first, 1).Should().Equal(CallerFaultLog);
        MachineHistory.Steps(calls[0].Events, 1).Should().Equal(CalleeFaultStep(0));
        foreach (var attempt in new[] { 2, 3 })
        {
            var (root, replayed) = MachineCallHistory.Project(driven.Events, attempt);
            MachineHistory.Steps(root, attempt).Should().Equal([CallerFaultStep(attempt - 1)], $"the caller's step of attempt {attempt}");
            MachineHistory.Log(root, attempt).Should().Equal([CallerFaultLog], $"the caller's log of attempt {attempt}");
            var callee = replayed.Should().ContainSingle().Subject;
            callee.Number.Should().Be(0, "the callee belongs to the call of the first attempt");
            MachineHistory.Steps(callee.Events, attempt).Should().Equal([CalleeFaultStep(attempt - 1)], $"the replayed step of the callee on attempt {attempt}");
            MachineHistory.Log(callee.Events, attempt).Should().Equal([CalleeFaultLog], $"the replayed log of the callee on attempt {attempt}");
        }
    }
}
