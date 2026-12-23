using System.Collections.Concurrent;
using System.Text.Json;
using ReeveWorkflow.Abstractions;

namespace AotConsumer;

public sealed class FailingBlockFactory : IWorkflowBlockFactory
{
    public const string TypeId = "fixture.fail";

    private readonly ConcurrentDictionary<(Guid?, string?), int> calls = new();

    public string BlockTypeId => TypeId;

    public string DisplayName => "Fail";

    public string Description => "Throws as many times as it is configured to, and answers afterwards.";

    public string Category => "Fixture";

    public IReadOnlyCollection<BlockPortDefinition> Inputs =>
    [
        new("Times", "Times", PortValueType.Int, false),
        new("Weights", "Weights", PortValueType.OfDeclaration("Map<String,Number>"), false),
    ];

    public IReadOnlyCollection<BlockPortDefinition> Outputs => [new("Out", "Out", PortValueType.String, false)];

    public IReadOnlyCollection<BlockConfigFieldDefinition> ConfigurationSchema =>
        [new("Times", "Times", ConfigFieldType.Int, Required: false)];

    public bool IsIdempotent => true;

    public IWorkflowBlockPlugin Create() => new FailingBlock(calls);

    private sealed class FailingBlock(ConcurrentDictionary<(Guid?, string?), int> calls) : IWorkflowBlockPlugin
    {
        public Task<IReadOnlyDictionary<string, object?>> ExecuteAsync(
            IReadOnlyDictionary<string, object?> inputs, WorkflowBlockContext context, CancellationToken cancellationToken)
        {
            var times = inputs.TryGetValue("Times", out var configured) && configured is not null ? Convert.ToInt32(configured) : int.MaxValue;
            return calls.AddOrUpdate((context.ExecutionId, context.NodeId), 1, (_, seen) => seen + 1) <= times
                ? throw new HttpRequestException("The fixture block fails.")
                : Task.FromResult<IReadOnlyDictionary<string, object?>>(new Dictionary<string, object?> { ["Out"] = "recovered" });
        }
    }
}

public sealed class SleeperBlockFactory(TimeProvider clock) : IWorkflowBlockFactory
{
    public const string TypeId = "fixture.sleeper";

    public string BlockTypeId => TypeId;

    public string DisplayName => "Sleeper";

    public string Description => "Waits until an hour from now.";

    public string Category => "Fixture";

    public IReadOnlyCollection<BlockPortDefinition> Inputs => [];

    public IReadOnlyCollection<BlockPortDefinition> Outputs =>
    [
        new("Completed", "Completed", PortValueType.Boolean, false),
        new("DurationMs", "Duration (ms)", PortValueType.Int, false),
    ];

    public bool IsIdempotent => true;

    public bool CanSuspend => true;

    public IWorkflowBlockPlugin Create() => new SleeperBlock(clock);

    private sealed class SleeperBlock(TimeProvider clock) : IWorkflowBlockPlugin, IWorkflowLeafWaits
    {
        public Task<WorkflowLeafAnswer> ExecuteOrWaitAsync(
            IReadOnlyDictionary<string, object?> inputs, WorkflowBlockContext context, CancellationToken cancellationToken) =>
            Task.FromResult(WorkflowLeafAnswer.Wait(new WorkflowWaitUntil(clock.GetUtcNow().AddHours(1), 3_600_000)));

        public Task<IReadOnlyDictionary<string, object?>> ExecuteAsync(
            IReadOnlyDictionary<string, object?> inputs, WorkflowBlockContext context, CancellationToken cancellationToken) =>
            throw new WorkflowBlockNotExecutableException(TypeId);
    }
}

public sealed class DoorBlockFactory : IWorkflowBlockFactory
{
    public const string TypeId = "fixture.door";

    public const string Key = "door";

    public string BlockTypeId => TypeId;

    public string DisplayName => "Door";

    public string Description => "Waits for the door's trigger.";

    public string Category => "Fixture";

    public IReadOnlyCollection<BlockPortDefinition> Inputs => [];

    public IReadOnlyCollection<BlockPortDefinition> Outputs => [new("Out", "Out", PortValueType.String, false)];

    public bool IsIdempotent => true;

    public bool CanSuspend => true;

    public IWorkflowBlockPlugin Create() => new DoorBlock();

    private sealed class DoorBlock : IWorkflowBlockPlugin, IWorkflowLeafWaits, IWorkflowResumedOutputs
    {
        public Task<WorkflowLeafAnswer> ExecuteOrWaitAsync(
            IReadOnlyDictionary<string, object?> inputs, WorkflowBlockContext context, CancellationToken cancellationToken) =>
            Task.FromResult(WorkflowLeafAnswer.Wait(new WorkflowWaitTrigger([Key])));

        public Task<IReadOnlyDictionary<string, object?>> ExecuteAsync(
            IReadOnlyDictionary<string, object?> inputs, WorkflowBlockContext context, CancellationToken cancellationToken) =>
            throw new WorkflowBlockNotExecutableException(TypeId);

        public IReadOnlyDictionary<string, object?> ResumedOutputs(JsonElement outcome, WorkflowBlockContext context) =>
            new Dictionary<string, object?> { ["Out"] = outcome.GetProperty("opened").GetString() };
    }
}
