using AwesomeAssertions;
using ReeveWorkflow.Abstractions;
using ReeveWorkflow.Core.Execution;
using ReeveWorkflow.Core.Expressions;
using ReeveWorkflow.Core.Model;
using ReeveWorkflow.Core.Tests.TestSupport;

namespace ReeveWorkflow.Core.Tests.Execution;

public class HostNamespaceRunTests
{
    [Fact]
    public async Task A_namespace_the_host_registers_answers_during_a_run()
    {
        var seen = await ReadingAsync(Options(new KitchenDevices(), 2));

        seen.Should().Be(21.5, "a run evaluates the host's vocabulary, not an empty copy of it");
    }

    [Fact]
    public async Task A_shared_registration_receives_the_run_scope()
    {
        ExpressionNamespaceScope? received = null;
        var executionId = Guid.NewGuid();
        var triggerId = Guid.NewGuid();
        var envelope = new TriggerEnvelope(DateTimeOffset.UnixEpoch, new Dictionary<string, object?>());
        var options = new WorkflowGraphExecutorOptions
        {
            ExpressionNamespaces =
            [
                new WorkflowExpressionNamespace("device", 2, new TestCheck("device"), (scope, _) =>
                {
                    received = scope;
                    return Task.FromResult<IExpressionNamespaceResolver>(new TestNamespace("device", 21.5));
                })
            ]
        };
        var registry = new ReadingRegistry();
        var graph = Graph("expr:${device.kitchen.temperature}");

        await GraphRuns.RunAsync(
            GraphRuns.Unchecked(graph, registry, options.ExpressionNamespaces), registry,
            time => new WorkflowGraphExecutorOptions { TimeProvider = time, ExpressionNamespaces = options.ExpressionNamespaces },
            executionId: executionId, triggerId: triggerId, envelope: envelope);

        registry.Seen.Should().ContainSingle().Which.Should().Be(21.5d);
        received.Should().NotBeNull();
        received!.ExecutionId.Should().Be(executionId);
        received.TriggerId.Should().Be(triggerId);
        received.TriggerEnvelope!.FiredAtUtc.Should().Be(envelope.FiredAtUtc);
    }

    [Fact]
    public async Task A_registered_resolver_receives_its_key_alone()
    {
        string[]? received = null;
        var options = new WorkflowGraphExecutorOptions
        {
            ExpressionNamespaces =
            [
                new WorkflowExpressionNamespace("device", 2, new TestCheck("device"), (_, _) =>
                    Task.FromResult<IExpressionNamespaceResolver>(new RecordingResolver(segments =>
                    {
                        received = segments;
                        return ResolveResult.Resolved(21.5);
                    })))
            ]
        };

        await ReadingAsync(options);

        received.Should().Equal("kitchen", "temperature");
    }

    private static WorkflowGraphExecutorOptions Options(IExpressionNamespaceResolver resolver, int keySegments = 1) => new()
    {
        ExpressionNamespaces =
        [
            new WorkflowExpressionNamespace(resolver.Namespace, keySegments, new TestCheck(resolver.Namespace),
                (_, _) => Task.FromResult(resolver))
        ]
    };

    private static async Task<object?> ReadingAsync(WorkflowGraphExecutorOptions options)
    {
        var registry = new ReadingRegistry();

        await GraphRuns.RunAsync(
            GraphRuns.Unchecked(Graph("expr:${device.kitchen.temperature}"), registry, options.ExpressionNamespaces), registry,
            time => new WorkflowGraphExecutorOptions { TimeProvider = time, ExpressionNamespaces = options.ExpressionNamespaces });

        return registry.Seen.Should().ContainSingle().Subject;
    }

    private static WorkflowDefinition Graph(string expression) => new()
    {
        Nodes = [new WorkflowNodeDefinition
        {
            Id = "n",
            BlockTypeId = ReadingRegistry.BlockTypeId,
            Config = new Dictionary<string, System.Text.Json.JsonElement>
            {
                ["reading"] = System.Text.Json.JsonSerializer.SerializeToElement(expression)
            }
        }],
        Edges = []
    };

    private sealed class KitchenDevices : IExpressionNamespaceResolver
    {
        public string Namespace => "device";

        public ResolveResult Resolve(string[] segments) =>
            segments is ["kitchen", "temperature"]
                ? ResolveResult.Resolved(21.5)
                : ResolveResult.Failed();
    }

    private sealed record TestCheck(string Namespace, string Term = "Number") : IExpressionNamespaceStaticCheck
    {
        public NamespacePathCheckAnswer CheckWithKeyType(IReadOnlyList<string> segments) => new(NamespacePathCheck.Yes, Term);
    }

    private sealed class RecordingResolver(Func<string[], ResolveResult> resolve) : IExpressionNamespaceResolver
    {
        public string Namespace => "device";
        public ResolveResult Resolve(string[] segments) => resolve(segments);
    }

    private sealed class ReadingRegistry : IWorkflowBlocks
    {
        public const string BlockTypeId = "test.reading";

        public List<object?> Seen { get; } = [];

        public IWorkflowBlockFactory? Find(string blockTypeId) =>
            blockTypeId == BlockTypeId ? new ReadingFactory(Seen) : null;

        public bool ContainsPrivilegedBlock(string? definitionJson) => false;

        public IReadOnlyCollection<IWorkflowBlockFactory> GetAll() => [new ReadingFactory(Seen)];
    }

    private sealed class ReadingFactory(List<object?> seen) : IWorkflowBlockFactory
    {
        public string BlockTypeId => ReadingRegistry.BlockTypeId;
        public string DisplayName => "Reading";
        public string Description => "Records what the walk resolved for one expression.";
        public string Category => "test";
        public IReadOnlyCollection<BlockPortDefinition> Inputs => [];
        public IReadOnlyCollection<BlockPortDefinition> Outputs => [];
        public IWorkflowBlockPlugin Create() => new ReadingBlock(seen);
    }

    private sealed class ReadingBlock(List<object?> seen) : IWorkflowBlockPlugin
    {
        public Task<IReadOnlyDictionary<string, object?>> ExecuteAsync(
            IReadOnlyDictionary<string, object?> inputs, WorkflowBlockContext context, CancellationToken cancellationToken)
        {
            seen.Add(inputs.TryGetValue("reading", out var reading) ? reading : "<absent>");
            return Task.FromResult<IReadOnlyDictionary<string, object?>>(new Dictionary<string, object?>());
        }
    }

    private sealed record TestNamespace(string Namespace, double Value) : IExpressionNamespaceResolver
    {
        public ResolveResult Resolve(string[] segments) =>
            ResolveResult.Resolved(Value);
    }
}
