using System.Text.Json;
using AwesomeAssertions;
using ReeveWorkflow.Abstractions;
using ReeveWorkflow.Core.Compilation;
using ReeveWorkflow.Core.Execution;
using ReeveWorkflow.Core.Expressions;
using ReeveWorkflow.Core.Model;
using ReeveWorkflow.Core.Tests.TestSupport;
using ReeveWorkflow.Machine;
using ReeveWorkflow.Machine.Testing;
using Xunit;
using static ReeveWorkflow.Core.Tests.Compilation.CompilerTestGraphs;

namespace ReeveWorkflow.Core.Tests.Execution;

public sealed class HostWaitRunTests
{
    private static readonly PortValueType Counts = PortValueType.MapOf(PortValueType.Int);

    [Fact]
    public async Task Map_keys_that_differ_only_in_case_reach_a_block_that_runs_after_a_park()
    {
        IReadOnlyDictionary<string, object?>? received = null;
        var blocks = new UncheckedWorkflowBlocks(
        [
            new HostBlock(
                "produce",
                (_, _) => Answer(("Meta", new Dictionary<string, long> { ["b"] = 2, ["X-A"] = 1, ["x-a"] = 3 })),
                outputs: [new("Meta", "Meta", Counts, true)]),
            new WaitingBlock("wait", WaitingBlock.Trigger()),
            new HostBlock(
                "consume",
                (inputs, _) =>
                {
                    received = inputs;
                    return Answer();
                },
                inputs: [new("Meta", "Meta", Counts, true)]),
        ]);
        var graph = Graph(
            [StartNode(), Node("produce", "produce"), Node("wait", "wait"), Node("consume", "consume")],
            [
                Edge("e0", "start", "produce"), Edge("e1", "produce", "wait"), Edge("e2", "wait", "consume"),
                Edge("e3", "produce", "consume", ("Meta", "Meta")),
            ]);

        var result = await DeliverAsync(graph, blocks);

        result.Events.OfType<NodeWaiting>().Should().ContainSingle();
        result.Outcome.Should().BeOfType<MachineOutcome.Completed>();
        received!["Meta"].Should().BeAssignableTo<IReadOnlyDictionary<string, long>>().Which.Should().BeEquivalentTo(
            new Dictionary<string, long> { ["b"] = 2, ["X-A"] = 1, ["x-a"] = 3 });
    }

    [Theory]
    [InlineData("""{"a":{"k":1,"k":2}}""")]
    [InlineData("""{"a":1,"a":2}""")]
    public async Task Delivered_trigger_data_that_repeats_a_member_name_fails_the_waiting_node(string data)
    {
        var ran = 0;
        var blocks = new UncheckedWorkflowBlocks(
        [
            new WaitingBlock("wait", WaitingBlock.Trigger(), outputs: [new("TriggerData", "TriggerData", PortValueType.OfDeclaration("Json?"), false)]),
            new HostBlock("after", (_, _) =>
            {
                ran++;
                return Answer();
            }),
        ]);
        var graph = Graph(
            [StartNode(), Node("wait", "wait"), Node("after", "after")],
            [Edge("e0", "start", "wait"), Edge("e1", "wait", "after")]);

        var result = await DeliverAsync(graph, blocks, new Dictionary<string, object?> { ["triggerData"] = JsonElement.Parse(data) });

        result.Failure().NodeId.Should().Be("wait");
        result.Failure().Code.Should().Be(WorkflowErrorCodes.BlockOutputTypeMismatch);
        result.Failure().Message.Should().Contain("a repeated member name");
        ran.Should().Be(0);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_trigger_wait_answers_no_data_when_it_times_out_and_no_evaluation_either_way(bool delivered)
    {
        var blocks = new UncheckedWorkflowBlocks(
        [
            new WaitingBlock(
                "wait", WaitingBlock.Trigger(),
                outputs:
                [
                    new("TriggerData", "TriggerData", PortValueType.OfDeclaration("Json?"), false),
                    new("LastEvaluation", "LastEvaluation", PortValueType.OfDeclaration("Boolean?"), false),
                ]),
        ]);
        var graph = Graph([StartNode(), Node("wait", "wait")], [Edge("e0", "start", "wait")]);

        var result = delivered
            ? await DeliverAsync(graph, blocks, new Dictionary<string, object?> { ["lastEvaluation"] = true })
            : await RunAsync(graph, blocks, Signature());

        var outputs = result.Step("wait").Outputs!;
        outputs.GetValueOrDefault("LastEvaluation", Null).ValueKind.Should().Be(JsonValueKind.Null);
        outputs.GetValueOrDefault("TriggerData", Null).ValueKind.Should().Be(JsonValueKind.Null);
    }

    private static readonly JsonElement Null = JsonElement.Parse("null");

    [Fact]
    public async Task A_predicate_wait_of_a_block_that_builds_no_resumed_outputs_never_parks_and_fails_the_node()
    {
        var blocks = new UncheckedWorkflowBlocks(
        [
            new WaitingBlock(
                "wait", WaitingBlock.Trigger(new WorkflowWaitCheck(WaitBlock.PredicatePort.Name)), inputs: [WaitBlock.PredicatePort]),
        ]);
        var graph = Graph(
            [StartNode(), Node("wait", "wait", new { Predicate = "expr:${value} > 20" })],
            [Edge("e0", "start", "wait")]);

        var result = await DeliverAsync(graph, blocks);

        result.Events.OfType<NodeWaiting>().Should().BeEmpty();
        result.Failure().Code.Should().Be(WorkflowErrorCodes.SuspendConfigInvalid);
    }

    [Theory]
    [InlineData(1, "satisfied", "poll", true)]
    [InlineData(2, "timed_out", "timeout", null)]
    public async Task A_recheck_over_a_host_namespace_tells_the_block_how_the_wait_ended(
        int compareTo, string outcome, string reason, bool? lastEvaluation)
    {
        var space = new WorkflowExpressionNamespace(
            "ctx", 1, new NumberCheck(), (_, _) => Task.FromResult<IExpressionNamespaceResolver>(new OneResolver()));
        var blocks = new UncheckedWorkflowBlocks(
        [
            new WaitingBlock(
                "wait",
                new WorkflowWaitRecheck(TimeSpan.FromSeconds(10), new WorkflowWaitCheck(WaitBlock.ConditionPort.Name), null, TimeSpan.FromMinutes(1)),
                inputs: [WaitBlock.ConditionPort],
                outputs:
                [
                    new("Outcome", "Outcome", PortValueType.String, false),
                    new("LastEvaluation", "LastEvaluation", PortValueType.OfDeclaration("Boolean?"), false),
                    new("_resumeReason", "Reason", PortValueType.OfDeclaration("String?"), false),
                ]),
        ]);
        var graph = Graph(
            [StartNode(), Node("wait", "wait", new { Condition = $"expr:${{ctx.a}} == {compareTo}" })],
            [Edge("e0", "start", "wait")]);
        var compiled = MachineCompiledWorkflow.Compile(
            graph, new CatalogueBlockShapeSource(blocks), Signature(), new CompilationOptions { NamespaceRegistrations = [space] });

        var result = await GraphRuns.RunAsync(
            compiled, blocks, time => new WorkflowGraphExecutorOptions { TimeProvider = time, ExpressionNamespaces = [space] });

        result.Outcome.Should().BeOfType<MachineOutcome.Completed>("the run ended {0}", result.Outcome);
        var outputs = result.Step("wait").Outputs!;
        outputs["Outcome"].GetString().Should().Be(outcome);
        outputs["_resumeReason"].GetString().Should().Be(reason);
        outputs["LastEvaluation"].ValueKind.Should().Be(lastEvaluation is null ? JsonValueKind.Null : JsonValueKind.True);
    }

    private sealed class NumberCheck : IExpressionNamespaceStaticCheck
    {
        public string Namespace => "ctx";

        public NamespacePathCheckAnswer CheckWithKeyType(IReadOnlyList<string> segments) => new(NamespacePathCheck.Yes, "Int");
    }

    private sealed class OneResolver : IExpressionNamespaceResolver
    {
        public string Namespace => "ctx";

        public ResolveResult Resolve(string[] segments) => ResolveResult.Resolved(1);
    }

    [Theory]
    [InlineData(null, "satisfied")]
    [InlineData("away", "timed_out")]
    public async Task An_optional_parameter_reads_the_same_in_a_wait_condition_inside_a_loop_and_after_the_park(
        string? supplied, string outcome)
    {
        var read = new List<object?>();
        var ledger = new RecordingLedger();
        var plan = new WaitPlan().Recheck("wait", TimeSpan.FromSeconds(10), timeout: TimeSpan.FromMinutes(1));
        var blocks = new UncheckedWorkflowBlocks(
        [
            new Blocks.ForLoopBlockFactory(),
            new WaitBlock(ledger, plan),
            new HostBlock(
                "read",
                (inputs, _) =>
                {
                    read.Add(inputs.GetValueOrDefault("v"));
                    return Answer();
                },
                inputs: [new("v", "v", PortValueType.OfDeclaration("String?"), false)]),
        ]);
        var loop = new WorkflowNodeDefinition
        {
            Id = "loop",
            BlockTypeId = "ForLoop",
            Config = Node("loop", "ForLoop", new { To = 1.0 }).Config,
            Passthrough = ["opt"],
            SubCanvases = new()
            {
                ["Body"] = Graph(
                    [
                        StartNode(), Node("wait", WaitBlock.DefaultTypeId, new { Condition = "expr:${parameter.opt} == null" }),
                        Node("read", "read", new { v = "expr:${parameter.opt}" }),
                    ],
                    [Edge("e0", "start", "wait"), Edge("e1", "wait", "read")]),
            },
        };
        var graph = Graph([StartNode(), loop], [Edge("e0", "start", "loop", ("opt", "opt"))]);
        var parameters = supplied is null ? [] : new Dictionary<string, object?> { ["opt"] = supplied };

        var result = await RunAsync(graph, blocks, Signature(inputs: [("opt", PortValueType.String, false)]), parameters);

        result.Events.OfType<NodeWaiting>().Should().ContainSingle();
        result.Events.OfType<NodeFinished>().Single(step => step.BlockTypeId == WaitBlock.DefaultTypeId)
            .Outputs!["Outcome"].GetString().Should().Be(outcome);
        read.Should().Equal(supplied);
    }

    private static Task<IReadOnlyDictionary<string, object?>> Answer(params (string Name, object? Value)[] outputs) =>
        Task.FromResult<IReadOnlyDictionary<string, object?>>(outputs.ToDictionary(o => o.Name, o => o.Value));

    private static Task<MachineDriveResult> DeliverAsync(
        WorkflowDefinition graph, IWorkflowBlocks blocks, IReadOnlyDictionary<string, object?>? data = null) =>
        RunAsync(graph, blocks, Signature(), null, [new MachineDelivery(MachineRuns.Start.AddMinutes(1), WaitingBlock.Key, data)]);

    private static Task<MachineDriveResult> RunAsync(
        WorkflowDefinition graph, IWorkflowBlocks blocks, CanvasSignature signature,
        IReadOnlyDictionary<string, object?>? parameters = null, IReadOnlyList<MachineDelivery>? deliveries = null) =>
        GraphRuns.RunAsync(
            MachineCompiledWorkflow.Compile(graph, new CatalogueBlockShapeSource(blocks), signature),
            blocks, parameters: parameters, deliveries: deliveries);
}
