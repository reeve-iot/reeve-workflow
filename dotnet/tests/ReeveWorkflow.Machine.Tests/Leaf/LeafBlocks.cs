using ReeveWorkflow.Abstractions;
using ReeveWorkflow.Core.Execution;
using ReeveWorkflow.Core.Hosting;

namespace ReeveWorkflow.Machine.Tests.Leaf;

internal sealed class SourceBlock : IWorkflowBlockFactory, IWorkflowBlockPlugin
{
    public const string Id = "src";

    public string BlockTypeId => Id;
    public string DisplayName => Id;
    public string Description => "";
    public string Category => "test";
    public bool IsIdempotent => true;
    public IReadOnlyCollection<BlockPortDefinition> Inputs => [];

    public IReadOnlyCollection<BlockPortDefinition> Outputs =>
    [
        new("Items", "Items", PortValueType.OfDeclaration("Collection<Int>"), false),
        new("Whole", "Whole", PortValueType.Int, false),
        new("Num", "Num", PortValueType.Number, false),
        new("Flag", "Flag", PortValueType.Boolean, false),
        new("Text", "Text", PortValueType.String, false),
        new("BoolText", "BoolText", PortValueType.String, false),
        new("Doc", "Doc", PortValueType.String, false),
    ];

    public IWorkflowBlockPlugin Create() => this;

    public Task<IReadOnlyDictionary<string, object?>> ExecuteAsync(
        IReadOnlyDictionary<string, object?> inputs, WorkflowBlockContext context, CancellationToken cancellationToken) =>
        Task.FromResult<IReadOnlyDictionary<string, object?>>(new Dictionary<string, object?>
        {
            ["Items"] = context.Types["Items"].CreateList([1L, 3L, 2L, 5L, 4L]),
            ["Whole"] = 7L,
            ["Num"] = 2.5,
            ["Flag"] = true,
            ["Text"] = "42",
            ["BoolText"] = "true",
            ["Doc"] = """{"a":[1,2]}""",
        });
}

internal sealed record ContextSnapshot(
    Guid ExecutionId, Guid UserId, string? NodeId, IReadOnlyDictionary<string, string> Types, IReadOnlyList<string> DeclaredOutputs,
    IReadOnlyDictionary<string, string> OutputTypes, bool HasSubCanvasExecutor, IReadOnlyDictionary<string, object?> Evaluated,
    IReadOnlyDictionary<string, string> Revealed, IReadOnlyList<string> AsyncLocalsSet);

internal sealed class ProbeBlock : IWorkflowBlockFactory, IWorkflowBlockPlugin
{
    public const string Id = "probe";

    public List<ContextSnapshot> Seen { get; } = [];

    public string BlockTypeId => Id;
    public string DisplayName => Id;
    public string Description => "";
    public string Category => "test";
    public bool IsIdempotent => true;

    public IReadOnlyCollection<BlockPortDefinition> Inputs =>
    [
        new("Prev", "Prev", PortValueType.OfDeclaration("Expression<String>"), false),
        new("Param", "Param", PortValueType.OfDeclaration("Expression<String?>"), false),
        new("Topic", "Topic", PortValueType.OfDeclaration("Expression<String>"), false),
        new("Exec", "Exec", PortValueType.OfDeclaration("Expression<String>"), false),
        new("When", "When", PortValueType.OfDeclaration("Expression<DateTime>"), false),
        new("Key", "Key", PortValueType.MapOf(PortValueType.String), false) { SecretValues = true },
    ];

    public IReadOnlyCollection<BlockPortDefinition> Outputs => [new("Done", "Done", PortValueType.Boolean, false)];

    public IWorkflowBlockPlugin Create() => this;

    private static IReadOnlyDictionary<string, object?> Evaluated(WorkflowBlockContext context, IReadOnlyDictionary<string, object?> inputs)
    {
        var none = new Dictionary<string, object?>();
        var evaluated = new Dictionary<string, object?>();
        foreach (var name in new[] { "Prev", "Param", "Topic", "Exec", "When" })
        {
            if (inputs.ContainsKey(name))
                evaluated[name] = context.Expressions.Evaluate(name, none);
        }

        return evaluated;
    }

    public async Task<IReadOnlyDictionary<string, object?>> ExecuteAsync(
        IReadOnlyDictionary<string, object?> inputs, WorkflowBlockContext context, CancellationToken cancellationToken)
    {
        var revealed = inputs.TryGetValue("Key", out var key) && key is IReadOnlyDictionary<string, string> entries
            ? await context.Secrets.RevealAsync("Key", entries, cancellationToken)
            : new Dictionary<string, string>();
        Seen.Add(new ContextSnapshot(
            context.ExecutionId, context.UserId, context.NodeId,
            context.Types.ToDictionary(entry => entry.Key, entry => entry.Value.Term.ToString()),
            context.DeclaredOutputs,
            (context.OutputTypes ?? new Dictionary<string, ClosedPortType>()).ToDictionary(entry => entry.Key, entry => entry.Value.Term.ToString()),
            context.SubCanvasExecutor is not null,
            Evaluated(context, inputs),
            revealed,
            AsyncLocalProbe.Set()));
        return new Dictionary<string, object?> { ["Done"] = true };
    }
}

internal sealed class RevealingCodec : IWorkflowSecretCodec
{
    public WorkflowSecretForm Classify(string value) =>
        value.StartsWith("enc:", StringComparison.Ordinal) ? WorkflowSecretForm.Protected : WorkflowSecretForm.Plain;

    public ValueTask<string> ProtectAsync(WorkflowSecretSite site, string plaintext, CancellationToken cancellationToken) =>
        ValueTask.FromResult("enc:" + plaintext);

    public ValueTask AdmitReferencesAsync(
        WorkflowSecretSave save, IReadOnlyList<string> bound, IReadOnlyList<string> unbound, CancellationToken cancellationToken) =>
        ValueTask.CompletedTask;

    public ValueTask<string> RevealAsync(WorkflowSecretSite site, string stored, CancellationToken cancellationToken) =>
        ValueTask.FromResult($"plain({stored.Substring(4)})@{site.NodeId}/{site.Input}/{site.Key}/{site.CanvasPath}");
}

internal static class AsyncLocalProbe
{
    public static List<string> Set()
    {
        var set = new List<string>();
        if (WorkflowRunPinScope.Consume() is not null)
            set.Add("WorkflowRunPinScope");
        if (WorkflowRunObservationScope.Consume() is not null)
            set.Add("WorkflowRunObservationScope");
        if (WorkflowSubRunOutcomeScope.Current is not null)
            set.Add("WorkflowSubRunOutcomeScope");
        if (WorkflowSubRunResumeScope.Current is not null)
            set.Add("WorkflowSubRunResumeScope");
        if (ReeveWorkflow.Blocks.SubWorkflowBlock.CurrentCallChain is not null)
            set.Add("SubWorkflowBlock._callChain");
        if (WorkflowCallDepthScope.Current != 0)
            set.Add("WorkflowCallDepthScope");
        if (WorkflowCheckpointPolicyScope.Current is not null)
            set.Add("WorkflowCheckpointPolicyScope");
        if (WorkflowVersionPinScope.Current is not null)
            set.Add("WorkflowVersionPinScope");
        if (WorkflowRunWrites.Find(Guid.Empty) is not null || WorkflowRunWrites.Find(LeafWorld.ExecutionId) is not null)
            set.Add("WorkflowRunWrites");
        if (WorkflowRunFrames.Current.Count != 0)
            set.Add("WorkflowRunFrames");
        if (WorkflowRunContinuationScope.Current is not null)
            set.Add("WorkflowRunContinuationScope");
        if (WorkflowResumedFailure.TakeFor(LeafWorld.ExecutionId, "n") is not null || WorkflowResumedFailure.TakeFor(LeafWorld.ExecutionId, "n") is not null)
            set.Add("WorkflowResumedFailure");
        if (WorkflowSleepResumption.Take(LeafWorld.ExecutionId, "n") is not null || WorkflowSleepResumption.Take(LeafWorld.ExecutionId, "n") is not null)
            set.Add("WorkflowSleepResumption");
        return set;
    }

    public const int Count = 13;
}
