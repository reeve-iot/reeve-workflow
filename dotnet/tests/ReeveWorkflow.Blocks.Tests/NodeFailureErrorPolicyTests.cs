using System.Text.Json;
using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using ReeveWorkflow.Abstractions;
using ReeveWorkflow.Core.Compilation;
using ReeveWorkflow.Core.Execution;
using ReeveWorkflow.Core.Expressions;
using ReeveWorkflow.Core.Model;
using Xunit;

namespace ReeveWorkflow.Blocks.Tests;

public sealed class NodeFailureErrorPolicyTests
{
    public enum Cause { ExpressionDivision, ExpressionOverflow, ExpressionAbsentVariable, Math, Coded, Other, AbsentRequiredInput }

    private const string HostCode = "host.depot-closed";

    public static TheoryData<Cause, string, string?> Expected => new()
    {
        { Cause.ExpressionDivision, "expression-runtime-error", "division-by-zero" },
        { Cause.ExpressionOverflow, "expression-runtime-error", "overflow" },
        { Cause.ExpressionAbsentVariable, "expression-runtime-error", "value-absent" },
        { Cause.Math, "block-failed", null },
        { Cause.Coded, HostCode, null },
        { Cause.Other, "block-failed", null },
        { Cause.AbsentRequiredInput, "required-input-value-absent", null },
    };

    public static TheoryData<Cause, Type> Thrown => new()
    {
        { Cause.ExpressionDivision, typeof(ExpressionEvaluationException) },
        { Cause.ExpressionOverflow, typeof(ExpressionEvaluationException) },
        { Cause.ExpressionAbsentVariable, typeof(ExpressionEvaluationException) },
        { Cause.Math, typeof(DivideByZeroException) },
        { Cause.Coded, typeof(HostCodedException) },
        { Cause.Other, typeof(InvalidOperationException) },
        { Cause.AbsentRequiredInput, typeof(WorkflowRequiredInputAbsentException) },
    };

    [Theory]
    [MemberData(nameof(Expected))]
    public async Task EmitError_writes_the_error_object_with_its_code_and_category(Cause cause, string code, string? category)
    {
        var outputs = await RunAsync(new Probe(), Root(Failing(cause, new NodeErrorConfig(NodeErrorPolicy.EmitError))));

        var error = (Dictionary<string, object?>)outputs["n"]["_error"]!;
        error["code"].Should().Be(code);
        if (category is null)
            error.Should().NotContainKey("category");
        else
            error["category"].Should().Be(category);
        error["nodeId"].Should().Be("n");
        outputs["n"].Keys.Should().Equal(["_error"], "a failure is never a value, and Math has no Error output");
    }

    [Theory]
    [MemberData(nameof(Expected))]
    public async Task ContinueWithDefault_writes_the_default_outputs_and_nothing_the_failure_made(Cause cause, string code, string? category)
    {
        _ = (code, category);
        var policy = new NodeErrorConfig(NodeErrorPolicy.ContinueWithDefault, """{"Result": 7}""");
        var outputs = await RunAsync(new Probe(), Root(Failing(cause, policy)));

        outputs["n"].Should().HaveCount(1);
        outputs["n"]["Result"].Should().Be(7L);
    }

    [Theory]
    [MemberData(nameof(Expected))]
    public async Task Skip_leaves_the_node_without_outputs_and_does_not_run_what_follows(Cause cause, string code, string? category)
    {
        _ = (code, category);
        var probe = new Probe();
        var outputs = await RunAsync(probe, Root(Failing(cause, new NodeErrorConfig(NodeErrorPolicy.Skip)), followedBy: true));

        outputs.Should().NotContainKey("n");
        outputs.Should().NotContainKey("after");
        probe.Marks.Should().NotContain("after");
    }

    [Theory]
    [MemberData(nameof(Thrown))]
    public async Task FailWorkflow_fails_the_run_naming_the_node_and_what_it_threw(Cause cause, Type inner)
    {
        var probe = new Probe();
        var run = () => RunAsync(probe, Root(Failing(cause, new NodeErrorConfig(NodeErrorPolicy.FailWorkflow)), followedBy: true));

        var failure = (await run.Should().ThrowAsync<MachineRunFailedException>()).Which.Failure;
        failure.NodeId.Should().Be("n");
        failure.ExceptionType.Should().Be(inner.Name);
        probe.Marks.Should().NotContain("after");
    }

    [Theory]
    [MemberData(nameof(Expected))]
    public async Task A_try_catch_is_told_the_code_and_category_of_the_node_that_failed(Cause cause, string code, string? category)
    {
        var probe = new Probe();
        var tryCatch = new WorkflowNodeDefinition
        {
            Id = "tc",
            BlockTypeId = "TryCatch",
            SubCanvases = new Dictionary<string, WorkflowDefinition> { ["Try"] = Branch(Failing(cause, null)), ["Catch"] = Caught() }
        };

        await RunAsync(probe, Root(tryCatch));

        probe.Caught.Should().ContainSingle().Which.Should().Be((code, category, "n"));
    }

    [Fact]
    public async Task A_required_input_with_no_value_stops_the_node_before_its_block_runs()
    {
        var probe = new Probe();
        await RunAsync(probe, Root(Failing(Cause.AbsentRequiredInput, new NodeErrorConfig(NodeErrorPolicy.EmitError))));

        probe.Marks.Should().NotContain("needs-ran");
    }

    [Fact]
    public async Task A_null_is_a_value_and_does_not_stop_a_required_input()
    {
        var probe = new Probe();
        var definition = new WorkflowDefinition
        {
            Nodes =
            [
                new WorkflowNodeDefinition { Id = "start", BlockTypeId = WorkflowGraphHelpers.WorkflowInputBlockTypeId },
                new WorkflowNodeDefinition { Id = "producer", BlockTypeId = NullWriterFactory.Id },
                new WorkflowNodeDefinition { Id = "n", BlockTypeId = NeedsFactory.Id }
            ],
            Edges =
            [
                new WorkflowConnectionDefinition { Id = "e1", SourceNodeId = "start", TargetNodeId = "producer", Mappings = Json(new { }) },
                new WorkflowConnectionDefinition
                {
                    Id = "e2", SourceNodeId = "producer", TargetNodeId = "n",
                    Mappings = Json(new Dictionary<string, object> { ["Needed"] = new { type = "direct", sourceOutputName = "Text" } })
                }
            ]
        };

        await RunAsync(probe, definition);

        probe.Marks.Should().Contain("needs-ran");
    }

    [Fact]
    public async Task A_wire_from_a_node_that_wrote_no_such_output_leaves_the_required_input_absent()
    {
        var probe = new Probe();
        var producer = new WorkflowNodeDefinition { Id = "producer", BlockTypeId = SilentFactory.Id };
        var consumer = new WorkflowNodeDefinition
        {
            Id = "n", BlockTypeId = NeedsFactory.Id, ErrorPolicy = new NodeErrorConfig(NodeErrorPolicy.EmitError)
        };
        var definition = new WorkflowDefinition
        {
            Nodes =
            [
                new WorkflowNodeDefinition { Id = "start", BlockTypeId = WorkflowGraphHelpers.WorkflowInputBlockTypeId },
                producer, consumer
            ],
            Edges =
            [
                new WorkflowConnectionDefinition { Id = "e1", SourceNodeId = "start", TargetNodeId = "producer", Mappings = Json(new { }) },
                new WorkflowConnectionDefinition
                {
                    Id = "e2", SourceNodeId = "producer", TargetNodeId = "n",
                    Mappings = JsonSerializer.SerializeToElement(new Dictionary<string, object> { ["Needed"] = new { type = "direct", sourceOutputName = "Text" } })
                }
            ]
        };

        var outputs = await RunAsync(probe, definition);

        ((Dictionary<string, object?>)outputs["n"]["_error"]!)["code"].Should().Be("required-input-value-absent");
        probe.Marks.Should().NotContain("needs-ran");
    }

    [Theory]
    [InlineData("")]
    [InlineData("  ")]
    [InlineData(null)]
    public async Task A_coded_exception_with_a_blank_code_or_a_throwing_getter_is_block_failed(string? code)
    {
        var probe = new Probe { CodeToThrow = code };
        var outputs = await RunAsync(probe, Root(Failing(Cause.Coded, new NodeErrorConfig(NodeErrorPolicy.EmitError))));

        ((Dictionary<string, object?>)outputs["n"]["_error"]!)["code"].Should().Be("block-failed");
    }

    [Fact]
    public async Task A_coded_message_of_the_library_is_the_code_of_the_failed_node()
    {
        var node = new WorkflowNodeDefinition
        {
            Id = "n", BlockTypeId = ThrowingFactory.Id, Config = ThrowConfig("enum"),
            ErrorPolicy = new NodeErrorConfig(NodeErrorPolicy.EmitError)
        };

        var outputs = await RunAsync(new Probe(), Root(node));

        var error = (Dictionary<string, object?>)outputs["n"]["_error"]!;
        error["code"].Should().Be("config_value_not_allowed");
        ((string)error["message"]!).Should().StartWith("config_value_not_allowed:");
    }

    private static WorkflowNodeDefinition Failing(Cause cause, NodeErrorConfig? policy)
    {
        var node = cause switch
        {
            Cause.ExpressionDivision => ExpressionNode("expr: 1 / 0"),
            Cause.ExpressionOverflow => ExpressionNode("expr: 9223372036854775807 + 1"),
            Cause.ExpressionAbsentVariable => ExpressionNode("expr: ${previous.silent.Result} + 1"),
            Cause.Math => new WorkflowNodeDefinition
            {
                Id = "n", BlockTypeId = "Math",
                Config = new Dictionary<string, JsonElement> { ["A"] = Json(5), ["B"] = Json(0), ["Op"] = Json("Div") }
            },
            Cause.Coded => new WorkflowNodeDefinition { Id = "n", BlockTypeId = ThrowingFactory.Id, Config = ThrowConfig("coded") },
            Cause.Other => new WorkflowNodeDefinition { Id = "n", BlockTypeId = ThrowingFactory.Id, Config = ThrowConfig("other") },
            _ => new WorkflowNodeDefinition { Id = "n", BlockTypeId = NeedsFactory.Id },
        };
        node.ErrorPolicy = policy;
        return node;
    }

    private static WorkflowNodeDefinition ExpressionNode(string text) => new()
    {
        Id = "n", BlockTypeId = "Expression",
        Config = new Dictionary<string, JsonElement> { ["Expression"] = Json(text) }
    };

    private static Dictionary<string, JsonElement> ThrowConfig(string kind) => new() { ["Kind"] = Json(kind) };

    private static JsonElement Json<T>(T value) => JsonSerializer.SerializeToElement(value);

    private static WorkflowDefinition Root(WorkflowNodeDefinition node, bool followedBy = false) => Graph(node, followedBy);

    private static WorkflowDefinition Branch(WorkflowNodeDefinition node) => Graph(node, followedBy: false);

    private static WorkflowDefinition Graph(WorkflowNodeDefinition node, bool followedBy)
    {
        var nodes = new List<WorkflowNodeDefinition>
        {
            new() { Id = "in", BlockTypeId = WorkflowGraphHelpers.WorkflowInputBlockTypeId },
            node,
        };
        var edges = new List<WorkflowConnectionDefinition> { new() { Id = "e1", SourceNodeId = "in", TargetNodeId = node.Id, Mappings = Json(new { }) } };
        if (NeedsASilentProducer(node))
        {
            nodes.Add(new WorkflowNodeDefinition { Id = "silent", BlockTypeId = SilentFactory.Id });
            edges.Add(new WorkflowConnectionDefinition { Id = "e0", SourceNodeId = "in", TargetNodeId = "silent", Mappings = Json(new { }) });
            edges.Add(Silent(node));
        }

        if (followedBy)
        {
            nodes.Add(new WorkflowNodeDefinition
            {
                Id = "after", BlockTypeId = MarkFactory.Id, Config = new Dictionary<string, JsonElement> { ["Mark"] = Json("after") }
            });
            edges.Add(new WorkflowConnectionDefinition { Id = "e2", SourceNodeId = node.Id, TargetNodeId = "after", Mappings = Json(new { }) });
        }

        return new WorkflowDefinition { Nodes = nodes, Edges = edges };
    }

    private static bool NeedsASilentProducer(WorkflowNodeDefinition node) =>
        node.BlockTypeId == NeedsFactory.Id && node.Config is not { Count: > 0 }
        || node.Config is { } config && config.Values.Any(value => value.ToString().Contains("previous.silent", StringComparison.Ordinal));

    private static WorkflowConnectionDefinition Silent(WorkflowNodeDefinition node) => new()
    {
        Id = "e-silent", SourceNodeId = "silent", TargetNodeId = node.Id,
        Mappings = node.BlockTypeId == NeedsFactory.Id
            ? JsonSerializer.SerializeToElement(new Dictionary<string, object> { ["Needed"] = new { type = "direct", sourceOutputName = "Text" } })
            : JsonSerializer.SerializeToElement(new { }),
    };

    private static WorkflowDefinition Caught() => new()
    {
        Nodes =
        [
            new WorkflowNodeDefinition { Id = "cin", BlockTypeId = WorkflowGraphHelpers.WorkflowInputBlockTypeId },
            new WorkflowNodeDefinition { Id = "seen", BlockTypeId = CaughtFactory.Id },
        ],
        Edges =
        [
            new WorkflowConnectionDefinition
            {
                Id = "c", SourceNodeId = "cin", TargetNodeId = "seen",
                Mappings = JsonSerializer.SerializeToElement(new[] { "Code", "Category", "FailedNodeId" }
                    .ToDictionary(name => name, name => new { type = "direct", sourceOutputName = name })),
            },
        ],
    };

    private static async Task<Dictionary<string, IReadOnlyDictionary<string, object?>>> RunAsync(
        Probe probe, WorkflowDefinition definition)
    {
        var blocks = CompiledGraph.Blocks(
            new ThrowingFactory(probe), new NeedsFactory(probe), new MarkFactory(probe), new SilentFactory(), new NullWriterFactory(), new CaughtFactory(probe));
        return (await MachineGraph.RunAsync(definition, blocks)).Completed().Outputs;
    }

    private sealed class Probe
    {
        public List<string> Marks { get; } = [];
        public List<(string Code, string? Category, string? FailedNodeId)> Caught { get; } = [];

        public string? CodeToThrow { get; init; } = HostCode;
    }

    public sealed class HostCodedException(string? code) : Exception("the depot is closed"), IWorkflowCodedException
    {
        public string Code => code ?? throw new InvalidOperationException("no code");
    }

    private abstract class Factory(string id) : IWorkflowBlockFactory
    {
        public string BlockTypeId => id;
        public string DisplayName => id;
        public string Description => id;
        public string Category => "test";
        public virtual IReadOnlyCollection<BlockPortDefinition> Inputs => [];
        public virtual IReadOnlyCollection<BlockPortDefinition> Outputs => [new BlockPortDefinition("Result", "Result", PortValueType.Number, false)];
        public abstract IWorkflowBlockPlugin Create();
    }

    private sealed class ThrowingFactory(Probe probe) : Factory(Id)
    {
        public const string Id = "test.throws";
        public override IWorkflowBlockPlugin Create() => new Throwing(probe);

        private sealed class Throwing(Probe probe) : IWorkflowBlockPlugin
        {
            public Task<IReadOnlyDictionary<string, object?>> ExecuteAsync(
                IReadOnlyDictionary<string, object?> inputs, WorkflowBlockContext context, CancellationToken cancellationToken) =>
                (string?)inputs["Kind"] switch
                {
                    "coded" => throw new HostCodedException(probe.CodeToThrow),
                    "enum" => throw new WorkflowConfigValueNotAllowedException("n", "Op", ["Add"], "Sqrt"),
                    _ => throw new InvalidOperationException("the block's own failure"),
                };
        }
    }

    private sealed class NeedsFactory(Probe probe) : Factory(Id)
    {
        public const string Id = "test.needs";

        public override IReadOnlyCollection<BlockPortDefinition> Inputs =>
            [new BlockPortDefinition("Needed", "Needed", PortValueType.Of("String?"), true)];

        public override IWorkflowBlockPlugin Create() => new Needs(probe);

        private sealed class Needs(Probe probe) : IWorkflowBlockPlugin
        {
            public Task<IReadOnlyDictionary<string, object?>> ExecuteAsync(
                IReadOnlyDictionary<string, object?> inputs, WorkflowBlockContext context, CancellationToken cancellationToken)
            {
                probe.Marks.Add("needs-ran");
                return Task.FromResult<IReadOnlyDictionary<string, object?>>(new Dictionary<string, object?>());
            }
        }
    }

    private sealed class MarkFactory(Probe probe) : Factory(Id)
    {
        public const string Id = "test.mark";
        public override IWorkflowBlockPlugin Create() => new Mark(probe);

        private sealed class Mark(Probe probe) : IWorkflowBlockPlugin
        {
            public Task<IReadOnlyDictionary<string, object?>> ExecuteAsync(
                IReadOnlyDictionary<string, object?> inputs, WorkflowBlockContext context, CancellationToken cancellationToken)
            {
                probe.Marks.Add((string)inputs["Mark"]!);
                return Task.FromResult<IReadOnlyDictionary<string, object?>>(new Dictionary<string, object?>());
            }
        }
    }

    private sealed class SilentFactory() : Factory(Id)
    {
        public const string Id = "test.silent";

        public override IReadOnlyCollection<BlockPortDefinition> Outputs =>
        [
            new BlockPortDefinition("Result", "Result", PortValueType.Int, false),
            new BlockPortDefinition("Text", "Text", PortValueType.String, false),
        ];

        public override IWorkflowBlockPlugin Create() => new Silent();

        private sealed class Silent : IWorkflowBlockPlugin
        {
            public Task<IReadOnlyDictionary<string, object?>> ExecuteAsync(
                IReadOnlyDictionary<string, object?> inputs, WorkflowBlockContext context, CancellationToken cancellationToken) =>
                Task.FromResult<IReadOnlyDictionary<string, object?>>(new Dictionary<string, object?>());
        }
    }

    private sealed class NullWriterFactory() : Factory(Id)
    {
        public const string Id = "test.null-writer";

        public override IReadOnlyCollection<BlockPortDefinition> Outputs =>
            [new BlockPortDefinition("Text", "Text", PortValueType.Of("String?"), false)];

        public override IWorkflowBlockPlugin Create() => new NullWriter();

        private sealed class NullWriter : IWorkflowBlockPlugin
        {
            public Task<IReadOnlyDictionary<string, object?>> ExecuteAsync(
                IReadOnlyDictionary<string, object?> inputs, WorkflowBlockContext context, CancellationToken cancellationToken) =>
                Task.FromResult<IReadOnlyDictionary<string, object?>>(new Dictionary<string, object?> { ["Text"] = null });
        }
    }

    private sealed class CaughtFactory(Probe probe) : Factory(Id)
    {
        public const string Id = "test.caught";

        public override IReadOnlyCollection<BlockPortDefinition> Inputs =>
        [
            new BlockPortDefinition("Code", "Code", PortValueType.String, false),
            new BlockPortDefinition("Category", "Category", PortValueType.Of("String?"), false),
            new BlockPortDefinition("FailedNodeId", "FailedNodeId", PortValueType.Of("String?"), false),
        ];

        public override IWorkflowBlockPlugin Create() => new Caught(probe);

        private sealed class Caught(Probe probe) : IWorkflowBlockPlugin
        {
            public Task<IReadOnlyDictionary<string, object?>> ExecuteAsync(
                IReadOnlyDictionary<string, object?> inputs, WorkflowBlockContext context, CancellationToken cancellationToken)
            {
                probe.Caught.Add(((string)inputs["Code"]!, inputs.GetValueOrDefault("Category") as string, inputs.GetValueOrDefault("FailedNodeId") as string));
                return Task.FromResult<IReadOnlyDictionary<string, object?>>(new Dictionary<string, object?>());
            }
        }
    }
}
