using System.Text.Json;
using AwesomeAssertions;
using ReeveWorkflow.Abstractions;
using ReeveWorkflow.Core.Model;
using ReeveWorkflow.Machine.Testing;

namespace ReeveWorkflow.Machine.Tests.Core;

public sealed class MachineObservedInputsTests
{
    internal static MachineScenario LeafInputOverTheCap()
    {
        return new MachineScenario("a leaf input of 9 KiB", () =>
        {
            var world = CoreWorld.Chain(["a", "b"]);
            world.State.Behaviours["a"] = _ => Task.FromResult<IReadOnlyDictionary<string, object?>>(
                new Dictionary<string, object?> { ["Out"] = new string('x', 9000), ["Extra"] = "x" });
            return world.World.WithStart(world.Begin());
        });
    }

    [Fact]
    public async Task A_leaf_input_over_the_payload_cap_is_recorded_as_1x_records_it()
    {
        var scenario = LeafInputOverTheCap();

        var report = await MachineHarness.DifferentialAsync(scenario);

        report.Steps.Should().BeGreaterThan(0);
    }

    internal static MachineScenario ContainerInputOverTheCap()
    {
        var big = ContainerPrograms.Big(8000);
        return new MachineScenario("an IterateOver collection over four caps", () =>
        {
            var world = big.World();
            return world.World.WithStart(big.Begin(world));
        });
    }

    [Fact]
    public async Task A_container_input_over_the_payload_cap_is_recorded_as_1x_records_it()
    {
        var scenario = ContainerInputOverTheCap();

        var report = await MachineHarness.DifferentialAsync(scenario);

        report.Steps.Should().BeGreaterThan(0);
    }

    internal static MachineScenario RefusedContainerInputOverTheCap()
    {
        var big = ContainerPrograms.BigRefused(8000);
        return new MachineScenario("an IterateOver refused with a collection over four caps", () =>
        {
            var world = big.World();
            return world.World.WithStart(big.Begin(world));
        });
    }

    [Fact]
    public async Task A_container_that_fails_with_an_input_over_the_payload_cap_is_recorded_as_1x_records_it()
    {
        var scenario = RefusedContainerInputOverTheCap();

        var report = await MachineHarness.DifferentialAsync(scenario);

        report.Steps.Should().BeGreaterThan(0);
    }

    private static MachineScenario Waiting() => new("a wait with a delivery and a run retry", () =>
    {
        var world = WaitPrograms.Faulting(NodeErrorPolicy.FailWorkflow, laterFailure: "b");
        var start = world.World.Begin(timeoutSeconds: 3600, retry: new WorkflowRetryPolicy { MaxAttempts = 2, InitialDelayMs = 700 });
        return world.World.World.WithStart(start).WithDeliveries([new MachineDelivery(CoreWorld.Start.AddHours(1), "k")]);
    });

    private static MachineScenario Retrying() => new("a leaf retried with a backoff", () =>
    {
        var scenario = MachineCoreDrivenTests.Scenarios["a retry with a backoff"];
        var world = scenario.World();
        return world.World.WithStart(scenario.Begin(world));
    });

    public static TheoryData<string> Names() => ["wait", "call", "retry"];

    [Theory]
    [MemberData(nameof(Names))]
    public async Task Every_event_input_and_outcome_of_a_run_is_plain_data_that_serializes_by_its_runtime_type_and_reads_back_equal(string name)
    {
        var scenario = name switch
        {
            "wait" => Waiting(),
            "call" => CallPrograms.Of("call: a callee of two leaves"),
            _ => Retrying(),
        };

        var run = await new MachineReferenceDriver(scenario.Create()).RunAsync();

        var values = run.Steps.Select(step => (object?)step.Input).Where(input => input is not null)
            .Concat(run.Events).Append(run.Outcome).ToList();
        values.Should().NotBeEmpty();
        foreach (var value in values)
        {
            var json = JsonSerializer.Serialize(value, value!.GetType());
            var read = JsonSerializer.Deserialize(json, value.GetType());
            MachineCanonical.Json(read).Should().Be(MachineCanonical.Json(value), json);
        }
    }

    public static TheoryData<string> TypedOutputPrograms() =>
    [
        "library: conversions, math, expression and coalesce chained",
        "library: Filter, JsonToText, TextToJson, ParseJson and a projection wire",
        "library: parameters, an optional parameter filled with null, now and an input wired to an output",
        "library: several output nodes",
    ];

    [Theory]
    [MemberData(nameof(TypedOutputPrograms))]
    public async Task The_outputs_of_a_run_read_back_typed_as_the_1x_run_returns_them_with_an_undeclared_output_untyped(string name)
    {
        var scenario = M4Programs.Of(name);
        var oneX = await MachineOneXRunner.RunAsync(scenario.Create());
        var world = scenario.Create();
        var driven = await new MachineReferenceDriver(world).RunAsync();

        var completed = driven.Outcome.Should().BeOfType<MachineOutcome.Completed>().Subject;
        var program = world.Compiled.Lower();
        var read = RunImageValues.ReadRunOutputs(program, completed.Outputs);
        var undeclared = RunImageValues.ReadRunOutputs(
            program, new Dictionary<string, JsonElement>(completed.Outputs) { ["Extra"] = JsonSerializer.SerializeToElement(new { a = 1 }) });

        MachineCanonical.Json(read).Should().Be(MachineCanonical.Json(oneX.Outputs));
        undeclared["Extra"].Should().BeAssignableTo<IReadOnlyDictionary<string, object?>>().Which["a"].Should().Be(1L);
    }

    [Fact]
    public async Task The_outputs_of_a_linked_run_are_read_with_the_types_of_the_root_and_not_of_a_callee()
    {
        var scenario = CallPrograms.Of("call: a callee of two leaves");
        var world = scenario.Create();
        var driven = await new MachineReferenceDriver(world).RunAsync();

        var read = RunImageValues.ReadRunOutputs(world.Compiled.Lower(), driven.Outcome.Should().BeOfType<MachineOutcome.Completed>().Which.Outputs);

        read.Should().ContainKey("Result").WhoseValue.Should().BeOfType<string>();
    }
}
