using AwesomeAssertions;
using ReeveWorkflow.Abstractions;
using ReeveWorkflow.Core.Model;
using ReeveWorkflow.Machine.Testing;

namespace ReeveWorkflow.Machine.Tests.Core;

public sealed class WaitProgramTests
{
    private static readonly DateTimeOffset T = CoreWorld.Start;

    private static readonly IReadOnlyDictionary<string, WaitScenario> Table = Build();

    public static TheoryData<string> Names() => [.. Table.Keys];

    private static readonly IReadOnlyDictionary<string, WaitScenario> Retried = BuildRetried();

    public static TheoryData<string> RetriedNames() => [.. Retried.Keys];

    public static TheoryData<string> AllNames() => [.. Table.Keys, .. Retried.Keys];

    private static WorkflowRetryPolicy TwoAttempts() => new() { MaxAttempts = 2, InitialDelayMs = 0 };

    private static IReadOnlyList<MachineDelivery> FaultAfterAMinute() =>
        [new MachineDelivery(T.AddMinutes(1), "k", new Dictionary<string, object?> { ["data"] = "fault" })];

    internal const string SkipName = "a faulted wake under skip with a later failure";

    internal const string ContinueName = "a faulted wake under continue with default with a later failure";

    internal const string SecondWakeName = "a second wake in a loop body replacing a faulted one, with a later failure";

    internal const string EmitName = "a faulted wake under emit error with a later failure";

    private static Dictionary<string, WaitScenario> BuildRetried() => new(StringComparer.Ordinal)
    {
        [Faulted().Name] = Faulted(),
        [SkipName] = new(SkipName, WaitPrograms.SkippedWithALaterFailure, FaultAfterAMinute(), null, TwoAttempts()),
        [ContinueName] = new(
            ContinueName, () => WaitPrograms.Faulting(NodeErrorPolicy.ContinueWithDefault, """{"Out":"dflt","Outcome":"x","Data":""}""", "b"),
            FaultAfterAMinute(), null, TwoAttempts()),
        [EmitName] = new(EmitName, () => WaitPrograms.Faulting(NodeErrorPolicy.EmitError, null, "b"), FaultAfterAMinute(), null, TwoAttempts()),
        ["a wake whose block rethrows while it builds its outputs"] = new(
            "a wake whose block rethrows while it builds its outputs", () => WaitPrograms.Faulting(NodeErrorPolicy.FailWorkflow),
            [new MachineDelivery(T.AddMinutes(1), "k", new Dictionary<string, object?> { ["data"] = "rethrow" })], null, TwoAttempts()),
        ["a wake whose block suspends while it builds its outputs"] = new(
            "a wake whose block suspends while it builds its outputs", () => WaitPrograms.Faulting(NodeErrorPolicy.FailWorkflow),
            [new MachineDelivery(T.AddMinutes(1), "k", new Dictionary<string, object?> { ["data"] = "suspended" })], null, TwoAttempts()),
        ["a faulted wake in a loop body"] = new(
            "a faulted wake in a loop body", () => WaitPrograms.FaultedInALoop(1, NodeErrorPolicy.FailWorkflow), FaultAfterAMinute(), null, TwoAttempts()),
        ["a faulted wake in a try body with a later failure"] = new(
            "a faulted wake in a try body with a later failure", WaitPrograms.FaultedInATryBody, FaultAfterAMinute(), null, TwoAttempts()),
        [SecondWakeName] = new(
            SecondWakeName, () => WaitPrograms.FaultedInALoop(2, NodeErrorPolicy.ContinueWithDefault, """{"Out":"dflt","Outcome":"x","Data":""}"""),
            [.. FaultAfterAMinute(), new MachineDelivery(T.AddMinutes(2), "k")], null, TwoAttempts()),
        ["a faulted wake whose inputs are over the payload cap"] = new(
            "a faulted wake whose inputs are over the payload cap", () => WithAnInputOverTheCap(WaitPrograms.Faulting(NodeErrorPolicy.FailWorkflow)),
            FaultAfterAMinute(), null, TwoAttempts()),
        ["a faulted wake of a node whose retry count is not used"] = new(
            "a faulted wake of a node whose retry count is not used", () => WaitPrograms.Faulting(NodeErrorPolicy.FailWorkflow, unusedRetryCount: true),
            FaultAfterAMinute(), null, TwoAttempts()),
    };

    private static WaitWorld WithAnInputOverTheCap(WaitWorld world)
    {
        world.State.Behaviours["a"] = _ => Task.FromResult<IReadOnlyDictionary<string, object?>>(
            new Dictionary<string, object?> { ["Out"] = new string('x', 9000), ["Extra"] = "x" });
        return world;
    }

    internal static WaitScenario Faulted() => new(
        "a wake that faults under a run retry",
        () => WaitPrograms.Root((plan, _) => plan.Trigger("w", ["k"])),
        [
            new MachineDelivery(T.AddMinutes(1), "k", new Dictionary<string, object?> { ["data"] = "fault" }),
        ], null, new WorkflowRetryPolicy { MaxAttempts = 3, InitialDelayMs = 0 });

    private static Dictionary<string, WaitScenario> Build() => new(StringComparer.Ordinal)
    {
        ["a trigger wait delivered by the second of two keys"] = new(
            "a trigger wait delivered by the second of two keys",
            () => WaitPrograms.Root((plan, _) => plan.Trigger("w", ["k1", "k2"])),
            [new MachineDelivery(T.AddMinutes(5), "k2", new Dictionary<string, object?> { ["data"] = "payload" })]),
        ["a trigger wait that times out"] = new(
            "a trigger wait that times out",
            () => WaitPrograms.Root((plan, _) => plan.Trigger("w", ["k"], TimeSpan.FromSeconds(60))), []),
        ["a delivery that arrives with the timeout"] = new(
            "a delivery that arrives with the timeout",
            () => WaitPrograms.Root((plan, _) => plan.Trigger("w", ["k"], TimeSpan.FromSeconds(60))),
            [new MachineDelivery(T.AddSeconds(60), "k", new Dictionary<string, object?> { ["data"] = "payload" })]),
        ["a run retry after a wake restarts at the wake and the wait does not run again"] = new(
            "a run retry after a wake restarts at the wake and the wait does not run again",
            () =>
            {
                var world = WaitPrograms.Root((plan, _) => plan.Trigger("w", ["k"]));
                world.State.Throw("b", call => call < 2 ? new InvalidOperationException("again") : null);
                return world;
            },
            [new MachineDelivery(T.AddMinutes(1), "k")], null, new WorkflowRetryPolicy { MaxAttempts = 3, InitialDelayMs = 0 }),
        ["a trigger wait whose inputs are over the payload cap"] = new(
            "a trigger wait whose inputs are over the payload cap",
            () => WithAnInputOverTheCap(WaitPrograms.Root((plan, _) => plan.Trigger("w", ["k"]))),
            [new MachineDelivery(T.AddMinutes(1), "k")]),
        ["a delivery after the timeout is too late"] = new(
            "a delivery after the timeout is too late",
            () => WaitPrograms.Root((plan, _) => plan.Trigger("w", ["k"], TimeSpan.FromSeconds(60))),
            [new MachineDelivery(T.AddSeconds(90), "k")]),
        ["a trigger wait in a loop body, woken twice"] = new(
            "a trigger wait in a loop body, woken twice",
            () => WaitPrograms.ForLoop(2, (plan, _) => plan.Trigger("w", ["k"])),
            [new MachineDelivery(T.AddMinutes(1), "k"), new MachineDelivery(T.AddMinutes(2), "k")]),
        ["a trigger wait in a loop body whose retry count is not used, woken twice"] = new(
            "a trigger wait in a loop body whose retry count is not used, woken twice",
            () => WaitPrograms.ForLoopWithUnusedRetryCount(2, (plan, _) => plan.Trigger("w", ["k"])),
            [new MachineDelivery(T.AddMinutes(1), "k"), new MachineDelivery(T.AddMinutes(2), "k")]),
        ["a predicate wait with refused variables, a false one and a true one"] = new(
            "a predicate wait with refused variables, a false one and a true one",
            () => WaitPrograms.Predicate(),
            [
                new MachineDelivery(T.AddMinutes(1), "k", null, new Dictionary<string, object?> { ["value"] = 3L }),
                new MachineDelivery(T.AddMinutes(2), "k", null, new Dictionary<string, object?> { ["other"] = 9L }),
                new MachineDelivery(T.AddMinutes(3), "k", null, new Dictionary<string, object?> { ["value"] = 9L }),
            ]),
        ["a predicate wait that times out"] = new(
            "a predicate wait that times out",
            () => WaitPrograms.Predicate(timeout: TimeSpan.FromMinutes(5)),
            [new MachineDelivery(T.AddMinutes(1), "k", null, new Dictionary<string, object?> { ["value"] = 3L })]),
        ["a contract until"] = new(
            "a contract until",
            () => WaitPrograms.Root((plan, clock) => plan.Until("w", clock, TimeSpan.FromSeconds(5))), []),
        ["a template wait whose condition holds at the first check"] = new(
            "a template wait whose condition holds at the first check",
            () => WaitPrograms.Recheck("expr:${previous.a.Out} == \"a(n)\"", TimeSpan.FromSeconds(10)), []),
        ["a template wait whose condition never holds times out"] = new(
            "a template wait whose condition never holds times out",
            () => WaitPrograms.Recheck("expr:${previous.a.Out} == \"never\"", TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(35)), []),
    };

    public static MachineScenario ScenarioOf(string name)
    {
        var scenario = Table.TryGetValue(name, out var found) ? found : Retried[name];
        return new MachineScenario(name, () => scenario.Started(scenario.Create()));
    }

    [Theory]
    [MemberData(nameof(RetriedNames))]
    public async Task A_wait_program_with_a_run_retry_replays_the_wake_on_a_later_attempt_without_running_or_parking_the_wait_again(string name)
    {
        var scenario = Retried[name];

        var (machine, world) = await scenario.DriveAsync();

        machine.Events.Select(machineEvent => machineEvent.Attempt).Max().Should().BeGreaterThan(1, "a later attempt replays the wake");
        world.State.CallsOf("w").Should().Be(scenario.Deliveries.Count, "the block never runs again for a wake");
        machine.Events.OfType<NodeWaiting>().Should().HaveCount(scenario.Deliveries.Count, "the wait never parks again for a wake");
    }

    private static IReadOnlyList<string> StepsOf(MachineDriveResult machine, string node, int attempt) =>
        [.. MachineHistory.Steps(machine.Events, attempt).Where(line => line.StartsWith(node + "|", StringComparison.Ordinal))];

    [Fact]
    public async Task On_the_attempt_after_a_wake_that_continued_with_its_default_the_downstream_node_receives_the_default_again()
    {
        var (machine, _) = await Retried[ContinueName].DriveAsync();

        StepsOf(machine, "w", 2).Should().ContainSingle().Which.Should().Contain("|Succeeded|").And.Contain("\"Out\":\"dflt\"");
        StepsOf(machine, "b", 2).Should().ContainSingle().Which.Should().Contain("|Succeeded|").And.Contain("{\"In\":\"dflt\"}");
    }

    [Fact]
    public async Task On_the_attempt_after_a_wake_that_emitted_its_error_the_downstream_node_receives_what_the_error_output_gives_it_again()
    {
        var (machine, _) = await Retried[EmitName].DriveAsync();

        StepsOf(machine, "w", 2).Should().ContainSingle().Which.Should().Contain("_error");
        StepsOf(machine, "b", 2).Should().ContainSingle().Which.Should().Be("""b|script|Succeeded||-|-|{"Extra":"x","Out":"b()"}""");
    }

    [Fact]
    public async Task A_second_wake_replaces_the_faulted_one_as_the_point_the_next_attempt_replays()
    {
        var (machine, _) = await Retried[SecondWakeName].DriveAsync();

        StepsOf(machine, "w", 1).Should().HaveCount(2);
        StepsOf(machine, "w", 1).Should().Contain(line => line.Contains("dflt", StringComparison.Ordinal), "the first wake faulted");
        StepsOf(machine, "w", 2).Should().BeEmpty("the attempt restarts after the second wake, which completed the node");
        StepsOf(machine, "b", 2).Should().ContainSingle().Which.Should().Contain("|Succeeded|");
        machine.Outcome.Should().BeOfType<MachineOutcome.Completed>();
    }

    [Fact]
    public async Task On_the_attempt_after_a_wake_that_was_skipped_the_downstream_node_is_skipped_again_and_the_unrelated_one_runs()
    {
        var (machine, world) = await Retried[SkipName].DriveAsync();

        StepsOf(machine, "w", 2).Should().ContainSingle().Which.Should().Contain("|Skipped|");
        StepsOf(machine, "b", 2).Should().BeEmpty();
        MachineHistory.Log(machine.Events, 2).Should().Contain("b|Warning|" + ReeveWorkflow.Core.Execution.WorkflowWalkTexts.NodeSkipped);
        StepsOf(machine, "c", 2).Should().ContainSingle().Which.Should().Contain("|Succeeded|");
        world.State.CallsOf("b").Should().Be(0);
    }

    [Theory]
    [MemberData(nameof(AllNames))]
    public async Task A_wait_program_resumes_from_every_cut_in_pumped_mode(string name)
    {
        var report = await MachineHarness.CutAnywhereAsync(ScenarioOf(name));

        report.Cuts.Should().BeGreaterThan(3);
    }

    [Theory]
    [MemberData(nameof(AllNames))]
    public async Task A_wait_program_resumes_from_every_cut_in_awaited_mode(string name)
    {
        var scenario = ScenarioOf(name);

        var report = await MachineHarness.CutAnywhereAsync(new MachineScenario(name, () => scenario.Create().WithLeafMode(MachineLeafMode.Awaited)));

        report.Cuts.Should().BeGreaterThan(3);
    }

    private const string ProgramMismatchEnding = "The workflow or one of its blocks changed since the run began; resume the run on the program that wrote it, or end it.";

    private static void ShouldBeRefusedAsAnotherProgram(Exception? refused) =>
        refused.Should().BeOfType<RunImageException>().Which.Should().Match<RunImageException>(ex =>
            ex.Code == RunImageRules.ProgramMismatch
            && ex.Message.StartsWith("The run image belongs to the program ", StringComparison.Ordinal)
            && ex.Message.EndsWith(ProgramMismatchEnding, StringComparison.Ordinal));

    [Fact]
    public async Task A_run_parked_before_a_block_changed_its_shape_is_refused()
    {
        var (machine, world) = await Table["a trigger wait delivered by the second of two keys"].DriveAsync();
        var parked = machine.Steps.First(step => step.Image.Pending is RunImageWaiting).Image;
        var changed = world.World.World.WithCompiled(ProgramChange.WithAnotherWaitShape(world));

        var refused = await Record.ExceptionAsync(() => new MachineReferenceDriver(changed).ResumeAsync(parked));

        ShouldBeRefusedAsAnotherProgram(refused);
    }

    [Fact]
    public async Task A_run_parked_before_a_callee_changed_its_owner_is_refused()
    {
        var scenario = new WaitScenario("a call after a trigger wait", ProgramChange.CallingAfterAWait, [new MachineDelivery(T.AddMinutes(5), "k")]);
        var (machine, world) = await scenario.DriveAsync();
        var parked = machine.Steps.First(step => step.Image.Pending is RunImageWaiting).Image;
        var changed = world.World.World.WithCompiled(ProgramChange.WithAnotherCalleeOwner(world.World.Root));

        var refused = await Record.ExceptionAsync(() => new MachineReferenceDriver(changed).ResumeAsync(parked));

        ShouldBeRefusedAsAnotherProgram(refused);
    }
}
