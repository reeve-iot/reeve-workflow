using AwesomeAssertions;
using ReeveWorkflow.Core.Model;
using ReeveWorkflow.Machine.Testing;

namespace ReeveWorkflow.Machine.Tests.Core;

public sealed class MachineStartChainTests
{
    private static readonly Guid First = Guid.Parse("aaaaaaaa-1111-1111-1111-111111111111");

    private static readonly Guid Second = Guid.Parse("bbbbbbbb-2222-2222-2222-222222222222");

    private static readonly Guid Trigger = Guid.Parse("cccccccc-3333-3333-3333-333333333333");

    private static readonly IReadOnlyList<Guid> Lineage = [First, Second];

    private static readonly string Suffix = $"@{First},{Second}";

    private static readonly IReadOnlyDictionary<string, object?> Parameters = new Dictionary<string, object?> { ["Name"] = "n" };

    private static readonly WorkflowRetryPolicy RunRetry = new() { MaxAttempts = 2, InitialDelayMs = 700 };

    private static MachineScenario WithLineage(MachineScenario scenario) => new(scenario.Name, () =>
    {
        var world = scenario.Create();
        return world.WithStart(world.Start with { StartChain = Lineage });
    });

    [Fact]
    public async Task The_start_of_every_attempt_carries_the_trigger_id_and_the_start_chain_of_the_run()
    {
        var world = CoreWorld.Chain(["a", "b"]);
        world.State.Throw("b", call => call < 2 ? new InvalidOperationException("first attempt") : null);
        var start = world.BeginWith(Parameters, triggerId: Trigger, timeoutSeconds: 120, retry: RunRetry, startChain: Lineage);

        var run = await new MachineReferenceDriver(world.World).RunAsync(start);

        var starts = run.Events.OfType<RunStarted>().ToList();
        starts.Select(started => started.Attempt).Should().Equal(1, 2);
        starts.Should().OnlyContain(started => started.TriggerId == Trigger);
        starts.Should().OnlyContain(started => started.StartChain.SequenceEqual(Lineage));
        run.Image.StartChain.Should().Equal(Lineage);
    }

    [Fact]
    public async Task A_leaf_and_a_leaf_of_a_called_workflow_read_the_start_chain_of_the_run_in_their_context_where_1x_has_none()
    {
        var chain = CoreWorld.Chain(["a", "b"]);
        var call = CallPrograms.ScenarioOf("call: a callee of one leaf");
        var called = call.World();

        var onChain = await new MachineReferenceDriver(chain.World).RunAsync(chain.BeginWith(Parameters, startChain: Lineage));
        var onCall = await new MachineReferenceDriver(called.World).RunAsync(called.BeginWith(Parameters, startChain: Lineage));
        var oneX = await MachineOneXRunner.RunAsync(CoreWorld.Chain(["a", "b"]).World);

        MachineCanonical.Outcome(onChain.Outcome).Should().Contain($"b(a(n){Suffix}){Suffix}");
        string.Join("\n", MachineCanonical.Events(onCall.Events)).Should().Contain($"c#1{Suffix}");
        oneX.Outputs!["Result"].Should().Be("b(a(n))");
    }

    [Fact]
    public async Task A_parked_leaf_reads_the_start_chain_of_the_run_in_the_context_that_builds_its_outputs_at_the_wake()
    {
        var world = WaitWorlds.Trigger();
        var start = world.World.BeginWith(Parameters, triggerId: Trigger, timeoutSeconds: 3600, startChain: Lineage);
        var machine = world.World.World.WithStart(start).WithDeliveries([new MachineDelivery(CoreWorld.Start.AddHours(1), "k")]);

        var run = await new MachineReferenceDriver(machine).RunAsync(start);

        MachineCanonical.Outcome(run.Outcome).Should().Contain($"a(satisfied){Suffix}");
    }

    [Fact]
    public async Task A_run_with_no_chain_reads_an_empty_chain_and_a_null_chain_is_refused_at_the_start()
    {
        var world = CoreWorld.Chain(["a"]);

        var run = await new MachineReferenceDriver(world.World).RunAsync(world.Begin());
        var refused = () => MachineCore.Start(world.Linked, world.Policy, world.Begin() with { StartChain = null! }, CoreWorld.Start);

        run.Image.StartChain.Should().BeEmpty();
        refused.Should().Throw<ArgumentNullException>();
    }

    [Fact]
    public async Task A_run_with_a_chain_and_a_run_retry_resumes_from_every_cut_to_the_same_run()
    {
        var scenario = MachineCoreDrivenTests.Scenarios["a failed run that is attempted again"];
        var retried = new MachineScenario("a failed run that is attempted again, started with a chain", () =>
        {
            var world = scenario.World();
            return world.World.WithStart(scenario.Begin(world) with { StartChain = Lineage });
        });

        var report = await MachineHarness.CutAnywhereAsync(retried);

        report.Cuts.Should().BeGreaterThan(2);
    }

    [Fact]
    public async Task A_run_with_a_chain_that_waits_for_a_trigger_and_fails_after_it_resumes_from_every_cut_to_the_same_run()
    {
        var scenario = new MachineScenario("a trigger wait with a chain", () =>
        {
            var world = WaitPrograms.Faulting(NodeErrorPolicy.FailWorkflow, laterFailure: "b");
            var start = world.World.BeginWith(Parameters, triggerId: Trigger, timeoutSeconds: 3600, retry: RunRetry, startChain: Lineage);
            return world.World.World.WithStart(start).WithDeliveries([new MachineDelivery(CoreWorld.Start.AddHours(1), "k")]);
        });

        var report = await MachineHarness.CutAnywhereAsync(scenario);

        report.Cuts.Should().BeGreaterThan(5);
    }

    [Fact]
    public async Task A_run_with_a_chain_resumes_from_every_cut_of_a_call_to_the_same_run()
    {
        var report = await MachineHarness.CutAnywhereAsync(WithLineage(CallPrograms.Of("call: a callee of two leaves")));

        report.Cuts.Should().BeGreaterThan(2);
    }
}
