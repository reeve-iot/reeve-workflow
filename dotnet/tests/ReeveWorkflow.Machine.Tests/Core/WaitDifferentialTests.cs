using AwesomeAssertions;
using ReeveWorkflow.Abstractions;
using ReeveWorkflow.Core.Model;
using ReeveWorkflow.Machine.Testing;

namespace ReeveWorkflow.Machine.Tests.Core;

public sealed class WaitDifferentialTests
{
    private static readonly DateTimeOffset T = CoreWorld.Start;

    private static readonly IReadOnlyDictionary<string, WaitScenario> Table = Build();

    public static TheoryData<string> Names() => [.. Table.Keys];

    internal static WaitScenario Faulted() => new(
        "a wake that faults under a run retry",
        () => WaitPrograms.Root((plan, _) => plan.Trigger("w", ["k"])),
        [
            new MachineDelivery(T.AddMinutes(1), "k", new Dictionary<string, object?> { ["data"] = "fault" }),
        ], null, new WorkflowRetryPolicy { MaxAttempts = 3, InitialDelayMs = 1 });

    private sealed record NamedDifference(
        string Name, string Node, IReadOnlyList<string> MachineShows, IReadOnlyList<string> OneXShows,
        IReadOnlyList<string>? MachineLogShows = null, IReadOnlyList<string>? OneXLogShows = null);

    private static readonly IReadOnlyDictionary<string, NamedDifference> Named = new Dictionary<string, NamedDifference>(StringComparer.Ordinal)
    {
        ["a delivery that arrives with the timeout"] = new(
            "timeout-ignores-the-delivery-that-arrives-with-it", "b",
            ["""b|script|Succeeded||-|{"In":"w(timed_out)"}|{"Extra":"x","Out":"b(w(timed_out))"}"""],
            ["""b|script|Succeeded||-|{"In":"w(timed_out:\u0022payload\u0022)"}|{"Extra":"x","Out":"b(w(timed_out:\u0022payload\u0022))"}"""]),
        ["a contract until"] = new(
            "contract-until-records-the-node-once", "w",
            ["""w|wait|Succeeded||-|{"In":"a(n)"}|<woken>"""], ["""w|wait|Succeeded||-|{"In":"a(n)"}|<woken>""", """w|wait|Succeeded||-|{"DurationMs":null}|<woken>"""], ["""w|Info|Block 'Wait' requested suspension."""],
            ["""w|Info|Block 'Wait' requested suspension.""", """w|Info|Block 'wait' completed with 3 outputs after its parked sleep."""]),
    };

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
            [new MachineDelivery(T.AddMinutes(1), "k")], null, new WorkflowRetryPolicy { MaxAttempts = 3, InitialDelayMs = 1 }),
        ["a delivery after the timeout is too late"] = new(
            "a delivery after the timeout is too late",
            () => WaitPrograms.Root((plan, _) => plan.Trigger("w", ["k"], TimeSpan.FromSeconds(60))),
            [new MachineDelivery(T.AddSeconds(90), "k")]),
        ["a trigger wait in a loop body, woken twice"] = new(
            "a trigger wait in a loop body, woken twice",
            () => WaitPrograms.ForLoop(2, (plan, _) => plan.Trigger("w", ["k"])),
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

    [Theory]
    [MemberData(nameof(Names))]
    public async Task A_wait_program_agrees_with_the_real_1x_engine_resumer_and_waker(string name)
    {
        var runs = await WaitDifferential.RunAsync(Table[name]);

        runs.Machine.Outcome.Should().BeOfType<Completed>(runs.Machine.Outcome.ToString());
        runs.OneX.Journal.Opened.Single().Status.Should().Be(WorkflowExecutionStatus.Succeeded, runs.OneX.Describe());
        var machine = WaitDifferential.MachineLines(runs);
        var oneX = WaitDifferential.OneXLines(runs);
        machine.Steps.Should().Contain(step => step.Contains("|wait|Succeeded|") && step.EndsWith("<woken>"));
        machine.Log.Should().Contain(line => line.EndsWith("Block 'Wait' requested suspension."));
        var named = Named.GetValueOrDefault(name);
        if (named is null)
        {
            machine.Steps.Should().Equal(oneX.Steps, "the steps");
            machine.Log.Should().Equal(oneX.Log, "the log");
            return;
        }

        var machineLines = machine.Steps.Where(line => line.StartsWith(named.Node + "|")).ToList();
        var oneXLines = oneX.Steps.Where(line => line.StartsWith(named.Node + "|")).ToList();
        machineLines.Should().Equal(named.MachineShows, $"{named.Name}: the machine's lines for '{named.Node}'");
        oneXLines.Should().Equal(named.OneXShows, $"{named.Name}: the 1.x lines for '{named.Node}'");
        machineLines.Should().NotEqual(oneXLines, "an intended difference shows a difference");
        machine.Steps.Where(line => !line.StartsWith(named.Node + "|")).Should().Equal(oneX.Steps.Where(line => !line.StartsWith(named.Node + "|")));
        if (named.MachineLogShows is null)
        {
            machine.Log.Should().Equal(oneX.Log);
            return;
        }

        var machineLog = machine.Log.Where(line => line.StartsWith(named.Node + "|")).ToList();
        var oneXLog = oneX.Log.Where(line => line.StartsWith(named.Node + "|")).ToList();
        machineLog.Should().Equal(named.MachineLogShows, $"{named.Name}: the machine's log lines for '{named.Node}'");
        oneXLog.Should().Equal(named.OneXLogShows, $"{named.Name}: the 1.x log lines for '{named.Node}'");
        machineLog.Should().NotEqual(oneXLog, "an intended difference shows a difference");
        machine.Log.Where(line => !line.StartsWith(named.Node + "|")).Should().Equal(oneX.Log.Where(line => !line.StartsWith(named.Node + "|")));
    }

    public static MachineScenario ScenarioOf(string name)
    {
        var scenario = Table[name];
        return new MachineScenario(name, () =>
        {
            var world = scenario.Create();
            return world.World.World.WithStart(world.World.Begin()).WithDeliveries(scenario.Deliveries);
        });
    }

    [Theory]
    [MemberData(nameof(Names))]
    public async Task A_wait_program_resumes_from_every_cut_in_pumped_mode(string name)
    {
        var report = await MachineHarness.CutAnywhereAsync(ScenarioOf(name));

        report.Cuts.Should().BeGreaterThan(3);
    }

    [Theory]
    [MemberData(nameof(Names))]
    public async Task A_wait_program_resumes_from_every_cut_in_awaited_mode(string name)
    {
        var scenario = ScenarioOf(name);

        var report = await MachineHarness.CutAnywhereAsync(new MachineScenario(name, () => scenario.Create().WithLeafMode(MachineLeafMode.Awaited)));

        report.Cuts.Should().BeGreaterThan(3);
    }

    private static async Task AgreeAsync(WaitScenario scenario)
    {
        var runs = await WaitDifferential.RunAsync(scenario);
        var machine = WaitDifferential.MachineLines(runs);
        var oneX = WaitDifferential.OneXLines(runs);
        machine.Steps.Should().Equal(oneX.Steps, "the steps");
        machine.Log.Should().Equal(oneX.Log, "the log");
        runs.OneX.Journal.Opened.Single().Status.Should().Be(WorkflowExecutionStatus.Succeeded, runs.OneX.Describe());
    }

    [Fact]
    public async Task A_faulted_wake_with_a_run_retry_agrees_with_the_real_engine()
    {
        var runs = await WaitDifferential.RunAsync(Faulted());
        var machine = WaitDifferential.MachineLines(runs);
        var oneX = WaitDifferential.OneXLines(runs);

        machine.Steps.Should().Equal(oneX.Steps, "the steps");
        machine.Log.Should().Equal(oneX.Log, "the log");
        runs.OneX.Journal.Opened.Single().Status.Should().Be(WorkflowExecutionStatus.Failed, runs.OneX.Describe());
        runs.Machine.Outcome.Should().BeOfType<Failed>();
    }
}
