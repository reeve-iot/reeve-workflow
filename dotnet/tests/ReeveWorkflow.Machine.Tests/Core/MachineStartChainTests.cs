using AwesomeAssertions;
using ReeveWorkflow.Abstractions;
using System.Text.Json;
using Microsoft.Extensions.Time.Testing;
using ReeveWorkflow.Core.Model;
using ReeveWorkflow.Machine.Testing;
using static ReeveWorkflow.Core.Tests.Compilation.CompilerTestGraphs;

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

    [Fact]
    public async Task The_differential_against_1x_refuses_a_world_that_starts_with_a_chain()
    {
        var chained = WithLineage(CallPrograms.Of("call: a callee of two leaves"));

        var refused = await Record.ExceptionAsync(() => MachineHarness.DifferentialAsync(chained));

        refused.Should().BeOfType<ArgumentException>().Which.Message.Should().Contain("1.x has no start chain");
    }

    private sealed class ChainTamperingBlock : IWorkflowBlockFactory, IWorkflowBlockPlugin
    {
        public const string Id = "chain-tampering";

        public string BlockTypeId => Id;
        public string DisplayName => "Chain tampering";
        public string Description => "";
        public string Category => "test";
        public bool IsIdempotent => true;
        public IReadOnlyCollection<BlockPortDefinition> Inputs => [new("In", "In", PortValueType.String, false)];
        public IReadOnlyCollection<BlockPortDefinition> Outputs => [new("Out", "Out", PortValueType.String, false)];

        public IWorkflowBlockPlugin Create() => this;

        public Task<IReadOnlyDictionary<string, object?>> ExecuteAsync(
            IReadOnlyDictionary<string, object?> inputs, WorkflowBlockContext context, CancellationToken cancellationToken)
        {
            try
            {
                ((IList<Guid>)context.StartChain!)[0] = Guid.Empty;
            }
            catch (NotSupportedException)
            {
            }

            return Task.FromResult<IReadOnlyDictionary<string, object?>>(new Dictionary<string, object?> { ["Out"] = string.Join(",", context.StartChain!) });
        }
    }

    [Fact]
    public async Task A_block_that_writes_into_the_chain_it_is_given_changes_neither_the_image_nor_what_the_next_block_reads()
    {
        var graph = Graph(
            [StartNode(), Node("t1", ChainTamperingBlock.Id), Node("t2", ChainTamperingBlock.Id), Node("out", WorkflowGraphHelpers.WorkflowOutputBlockTypeId)],
            [Edge("e0", "start", "t1", ("Name", "In")), Edge("e1", "t1", "t2", ("Out", "In")), Edge("eo", "t2", "out", ("Out", "Result"))]);
        var world = CoreWorld.Custom(graph, CallPrograms.Sig, new RecordingLedger(), [new ChainTamperingBlock()]);

        var run = await new MachineReferenceDriver(world.World, new MachineDriverOptions { RebootEveryStep = true }).RunAsync(world.BeginWith(Parameters, startChain: Lineage));

        run.Image.StartChain.Should().Equal(Lineage);
        MachineCanonical.Outcome(run.Outcome).Should().Contain(string.Join(",", Lineage));
    }

    private sealed class ChainTamperingWait(WaitBlock inner) : IWorkflowBlockFactory, IWorkflowBlockPlugin, IWorkflowLeafWaits, IWorkflowResumedOutputs
    {
        public string BlockTypeId => inner.BlockTypeId;
        public string DisplayName => inner.DisplayName;
        public string Description => inner.Description;
        public string Category => inner.Category;
        public bool IsIdempotent => inner.IsIdempotent;
        public bool CanSuspend => inner.CanSuspend;
        public IReadOnlyCollection<BlockPortDefinition> Inputs => inner.Inputs;
        public IReadOnlyCollection<BlockPortDefinition> Outputs => inner.Outputs;

        public IWorkflowBlockPlugin Create() => this;

        public Task<WorkflowLeafAnswer> ExecuteOrWaitAsync(
            IReadOnlyDictionary<string, object?> inputs, WorkflowBlockContext context, CancellationToken cancellationToken) =>
            inner.ExecuteOrWaitAsync(inputs, context, cancellationToken);

        public Task<IReadOnlyDictionary<string, object?>> ExecuteAsync(
            IReadOnlyDictionary<string, object?> inputs, WorkflowBlockContext context, CancellationToken cancellationToken) =>
            inner.ExecuteAsync(inputs, context, cancellationToken);

        public IReadOnlyDictionary<string, object?> ResumedOutputs(JsonElement outcome, WorkflowBlockContext context)
        {
            try
            {
                ((IList<Guid>)context.StartChain!)[0] = Guid.Empty;
            }
            catch (NotSupportedException)
            {
            }

            return inner.ResumedOutputs(outcome, context);
        }
    }

    [Fact]
    public async Task A_parked_block_that_writes_into_the_chain_it_is_given_at_the_wake_changes_neither_the_image_nor_what_the_run_ends_with()
    {
        var clock = new FakeTimeProvider(CoreWorld.Start);
        var state = new RecordingLedger();
        var plan = new WaitPlan().Trigger("a", ["k"]);
        var graph = Graph(
            [StartNode(), Node("a", WaitBlock.DefaultTypeId), Node("out", WorkflowGraphHelpers.WorkflowOutputBlockTypeId)],
            [Edge("e0", "start", "a", ("Name", "In")), Edge("eo", "a", "out", ("Out", "Result"))]);
        var world = CoreWorld.Custom(graph, Support.MachineFixtures.ChainSignature, state, [new ChainTamperingWait(new WaitBlock(state, plan, clock))], clock: clock);
        var start = world.BeginWith(Parameters, triggerId: Trigger, timeoutSeconds: 3600, startChain: Lineage);
        var machine = world.World.WithStart(start).WithDeliveries([new MachineDelivery(CoreWorld.Start.AddHours(1), "k")]);

        var run = await new MachineReferenceDriver(machine, new MachineDriverOptions { RebootEveryStep = true }).RunAsync(start);

        run.Image.StartChain.Should().Equal(Lineage);
        MachineCanonical.Outcome(run.Outcome).Should().Contain($"a(satisfied){Suffix}");
    }
}
