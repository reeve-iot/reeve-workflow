using System.Text.Json;
using AwesomeAssertions;
using ReeveWorkflow.Abstractions;
using ReeveWorkflow.Core.Model;
using ReeveWorkflow.Machine;

namespace ReeveWorkflow.Blocks.Tests;

public sealed class ContainersOnTheMachineTests
{
    [Theory]
    [InlineData(0, 3, 1, new[] { 0, 1, 2 }, new[] { 0.0, 1.0, 2.0 })]
    [InlineData(0, 5, 2, new[] { 0, 1, 2 }, new[] { 0.0, 2.0, 4.0 })]
    [InlineData(5, 1, -2, new[] { 0, 1 }, new[] { 5.0, 3.0 })]
    [InlineData(0, 5, -1, new int[0], new double[0])]
    [InlineData(5, 5, 1, new int[0], new double[0])]
    public async Task A_for_loop_hands_its_body_the_index_and_the_current_value_up_to_an_exclusive_end(
        int from, int to, int step, int[] indices, double[] currents)
    {
        var probe = new Probe();
        var loop = Loop("ForLoop", probe, [("From", from), ("To", to), ("Step", step)], ("Index", "Index"), ("Current", "Current"));

        var outputs = await RunAsync(probe, loop);

        probe.Seen.Select(seen => Convert.ToInt32(seen["Index"])).Should().Equal(indices);
        probe.Seen.Select(seen => Convert.ToDouble(seen["Current"])).Should().Equal(currents);
        outputs["loop"]["Iterations"].Should().Be((long)indices.Length);
    }

    [Theory]
    [InlineData("WhileLoop", "MaxIterations", 100, "WhileLoop exceeded the maximum iteration limit of 100.")]
    [InlineData("WhileLoop", "MaxIterations", 1, "WhileLoop exceeded the maximum iteration limit of 1.")]
    [InlineData("ForLoop", "MaxIterations", 5, "ForLoop exceeded the maximum iteration limit of 5.")]
    [InlineData("IterateOver", "MaxItems", 4, "IterateOver exceeded the maximum item limit of 4.")]
    public async Task A_loop_runs_its_body_up_to_its_limit_and_then_fails(string loop, string port, int limit, string message)
    {
        var probe = new Probe { Continue = true };
        var node = Loop(loop, probe, [.. Endless(loop), (port, limit)]);

        var run = () => RunAsync(probe, node);

        (await run.Should().ThrowAsync<MachineRunFailedException>()).Which.Failure.Message.Should().Be(message);
        probe.Seen.Should().HaveCount(limit);
    }

    [Fact]
    public async Task A_while_loop_with_no_limit_given_stops_at_one_hundred()
    {
        var probe = new Probe { Continue = true };

        var run = () => RunAsync(probe, Loop("WhileLoop", probe, []));

        await run.Should().ThrowAsync<MachineRunFailedException>();
        probe.Seen.Should().HaveCount(100);
    }

    [Fact]
    public async Task An_iterate_over_of_a_collection_exactly_at_its_item_limit_completes()
    {
        var probe = new Probe();

        await RunAsync(probe, Loop("IterateOver", probe, [("Collection", new[] { 1, 2, 3, 4 }), ("MaxItems", 4)]));

        probe.Seen.Should().HaveCount(4);
    }

    private static (string Port, object Value)[] Endless(string loop) => loop switch
    {
        "ForLoop" => [("To", 1000)],
        "IterateOver" => [("Collection", Enumerable.Range(0, 50).ToArray())],
        _ => [],
    };

    private static WorkflowNodeDefinition Loop(string block, Probe probe, (string Port, object Value)[] config, params (string From, string To)[] read) => new()
    {
        Id = "loop",
        BlockTypeId = block,
        Config = config.ToDictionary(entry => entry.Port, entry => JsonSerializer.SerializeToElement(entry.Value)),
        SubCanvases = new()
        {
            ["Body"] = new WorkflowDefinition
            {
                Nodes =
                [
                    new() { Id = "bin", BlockTypeId = WorkflowGraphHelpers.WorkflowInputBlockTypeId },
                    new() { Id = "probe", BlockTypeId = probe.BlockTypeId },
                    new() { Id = "bout", BlockTypeId = WorkflowGraphHelpers.WorkflowOutputBlockTypeId },
                ],
                Edges =
                [
                    Wire("bin", "probe", read),
                    Wire("probe", "bout", block == "WhileLoop" ? [("Continue", "Continue")] : []),
                ],
            },
        },
    };

    private static WorkflowConnectionDefinition Wire(string source, string target, (string From, string To)[] mappings) => new()
    {
        Id = $"{source}-{target}",
        SourceNodeId = source,
        TargetNodeId = target,
        Mappings = JsonSerializer.SerializeToElement(mappings.ToDictionary(m => m.To, m => new { type = "direct", sourceOutputName = m.From })),
    };

    private static async Task<Dictionary<string, IReadOnlyDictionary<string, object?>>> RunAsync(Probe probe, WorkflowNodeDefinition loop)
    {
        var definition = new WorkflowDefinition
        {
            Nodes = [new() { Id = "start", BlockTypeId = WorkflowGraphHelpers.WorkflowInputBlockTypeId }, loop],
            Edges = [Wire("start", "loop", [])],
        };
        return (await MachineGraph.RunAsync(definition, CompiledGraph.Blocks(probe))).Completed().Outputs;
    }

    private sealed class Probe : IWorkflowBlockFactory, IWorkflowBlockPlugin
    {
        public bool Continue { get; init; }
        public List<IReadOnlyDictionary<string, object?>> Seen { get; } = [];
        public string BlockTypeId => "test.loop-probe";
        public string DisplayName => BlockTypeId;
        public string Description => "";
        public string Category => "test";

        public IReadOnlyCollection<BlockPortDefinition> Inputs =>
        [
            new("Index", "Index", PortValueType.Int, false),
            new("Current", "Current", PortValueType.Number, false),
        ];

        public IReadOnlyCollection<BlockPortDefinition> Outputs => [new("Continue", "Continue", PortValueType.Boolean, false)];

        public IWorkflowBlockPlugin Create() => this;

        public Task<IReadOnlyDictionary<string, object?>> ExecuteAsync(
            IReadOnlyDictionary<string, object?> inputs, WorkflowBlockContext context, CancellationToken cancellationToken)
        {
            Seen.Add(inputs);
            return Task.FromResult<IReadOnlyDictionary<string, object?>>(new Dictionary<string, object?> { ["Continue"] = Continue });
        }
    }
}
