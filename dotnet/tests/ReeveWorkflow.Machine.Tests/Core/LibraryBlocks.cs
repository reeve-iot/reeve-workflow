using ReeveWorkflow.Abstractions;
using ReeveWorkflow.Core.Compilation;
using ReeveWorkflow.Core.Expressions;

namespace ReeveWorkflow.Machine.Tests.Core;

internal sealed class EmitBlock(PortValueType type, Func<WorkflowBlockContext, object?> value, string blockTypeId = EmitBlock.Id) : IWorkflowBlockFactory, IWorkflowBlockPlugin
{
    public const string Id = "emit";

    public string BlockTypeId => blockTypeId;
    public string DisplayName => "Emit";
    public string Description => "";
    public string Category => "test";
    public bool IsIdempotent => true;
    public IReadOnlyCollection<BlockPortDefinition> Inputs => [];
    public IReadOnlyCollection<BlockPortDefinition> Outputs => [new("Out", "Out", type, false)];

    public IWorkflowBlockPlugin Create() => this;

    public Task<IReadOnlyDictionary<string, object?>> ExecuteAsync(
        IReadOnlyDictionary<string, object?> inputs, WorkflowBlockContext context, CancellationToken cancellationToken) =>
        Task.FromResult<IReadOnlyDictionary<string, object?>>(new Dictionary<string, object?> { ["Out"] = value(context) });
}

internal static class LibraryNamespaces
{
    public static IReadOnlyList<WorkflowExpressionNamespace> Host() =>
        [new("ctx", 1, new ContextCheck(), (scope, _) => Task.FromResult<IExpressionNamespaceResolver>(new ContextResolver(scope)))];

    public static IReadOnlyList<WorkflowExpressionNamespace> HostWithTrigger() =>
        [.. Host(), new("trigger", 1, new TopicCheck(), (_, _) => Task.FromResult<IExpressionNamespaceResolver>(new NoResolver()))];

    public static IReadOnlyList<WorkflowExpressionNamespace> Cancelling() =>
        [new("ctx", 1, new ContextCheck(), (_, _) => throw new OperationCanceledException("the lookup gave up"))];

    private sealed class ContextCheck : IExpressionNamespaceStaticCheck
    {
        public string Namespace => "ctx";

        public NamespacePathCheckAnswer CheckWithKeyType(IReadOnlyList<string> segments) =>
            segments is ["topic" or "exec"] ? new(NamespacePathCheck.Yes, "String") : NamespacePathCheckAnswer.No;
    }

    private sealed class TopicCheck : IExpressionNamespaceStaticCheck
    {
        public string Namespace => "trigger";

        public NamespacePathCheckAnswer CheckWithKeyType(IReadOnlyList<string> segments) =>
            segments is ["Topic"] ? new(NamespacePathCheck.Yes, "String") : NamespacePathCheckAnswer.No;
    }

    private sealed class NoResolver : IExpressionNamespaceResolver
    {
        public string Namespace => "trigger";

        public ResolveResult Resolve(string[] segments) => ResolveResult.Failed();
    }

    private sealed class ContextResolver(ExpressionNamespaceScope scope) : IExpressionNamespaceResolver
    {
        public string Namespace => "ctx";

        public ResolveResult Resolve(string[] segments) => segments[0] switch
        {
            "exec" => ResolveResult.Resolved(scope.ExecutionId.ToString()),
            "topic" when scope.TriggerEnvelope?.Payload.GetValueOrDefault("Topic") is string topic => ResolveResult.Resolved(topic),
            _ => ResolveResult.Failed(),
        };
    }
}
