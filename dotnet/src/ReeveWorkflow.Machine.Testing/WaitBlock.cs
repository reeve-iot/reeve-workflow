using System.Diagnostics.CodeAnalysis;
using System.Text.Json;
using ReeveWorkflow.Abstractions;
using ReeveWorkflow.Core.Execution;
using ReeveWorkflow.Core.Model;

namespace ReeveWorkflow.Machine.Testing;

/// <summary>How a <see cref="WaitBlock"/> fails to build the outputs of a wait that ran out.</summary>
[Experimental("RWMACHINE001")]
public enum TimeoutFault
{
    Throws,
    ReturnsNull,
    ReturnsWhatTheGateRefuses,
    CannotReadItsValue,
}

/// <summary>What each node of a <see cref="WaitBlock"/> asks for when it runs: a wait, or null to finish at once.</summary>
[Experimental("RWMACHINE001")]
public sealed class WaitPlan
{
    public Dictionary<string, Func<RecordingCall, WorkflowWait?>> Nodes { get; } = [];

    public HashSet<string> Silent { get; } = [];

    public Dictionary<string, TimeoutFault> TimeoutFaults { get; } = [];

    public WaitPlan Trigger(string node, IReadOnlyCollection<string> keys, TimeSpan? timeout = null, WorkflowWaitCheck? check = null, string? hostJson = null)
    {
        Nodes[node] = _ => new WorkflowWaitTrigger(keys, check, timeout, hostJson);
        return this;
    }

    public WaitPlan Recheck(string node, TimeSpan? interval, IReadOnlyCollection<string>? keys = null, TimeSpan? timeout = null)
    {
        Nodes[node] = _ => new WorkflowWaitRecheck(interval, new WorkflowWaitCheck(WaitBlock.ConditionPort.Name), keys, timeout);
        return this;
    }

    public WaitPlan Until(string node, TimeProvider clock, TimeSpan duration)
    {
        Nodes[node] = _ => new WorkflowWaitUntil(clock.GetUtcNow() + duration, (long)duration.TotalMilliseconds);
        return this;
    }
}

/// <summary>A block for scenarios that wait. It implements the leaf wait contract, answers what its <see cref="WaitPlan"/> says for its node, and throws the 1.x suspend exception from
/// <c>ExecuteAsync</c> for the same wait, so the machine and the 1.x executor run it from one description. It follows the harness's thread contract: it never awaits.</summary>
[Experimental("RWMACHINE001")]
public sealed class WaitBlock(
    RecordingLedger ledger, WaitPlan plan, TimeProvider clock, string blockTypeId = WaitBlock.DefaultTypeId, bool idempotent = true)
    : IWorkflowBlockFactory, IWorkflowBlockPlugin, IWorkflowLeafWaits, IWorkflowResumedOutputs
{
    public const string DefaultTypeId = "wait";

    public static readonly BlockPortDefinition ConditionPort = new("Condition", "Condition", PortValueType.OfDeclaration("Expression<Boolean>"), false);

    public static readonly BlockPortDefinition PredicatePort = new("Predicate", "Predicate", PortValueType.OfDeclaration("Expression<Boolean>"), false)
    {
        ScopeVariables = [new ExpressionScopeVariable("value", "Int")],
    };

    public string BlockTypeId => blockTypeId;
    public string DisplayName => "Wait";
    public string Description => "";
    public string Category => "test";
    public bool IsIdempotent => idempotent;
    public bool CanSuspend => true;

    public IReadOnlyCollection<BlockPortDefinition> Inputs =>
    [
        new("In", "In", PortValueType.String, false),
        ConditionPort,
        PredicatePort,
    ];

    public IReadOnlyCollection<BlockPortDefinition> Outputs =>
    [
        new("Out", "Out", PortValueType.String, false),
        new("Outcome", "Outcome", PortValueType.String, false),
        new("Data", "Data", PortValueType.String, false),
        new("Doc", "Doc", PortValueType.OfDeclaration("Json?"), false),
    ];

    public IWorkflowBlockPlugin Create() => this;

    private (RecordingCall Call, WorkflowWait? Wait) Planned(IReadOnlyDictionary<string, object?> inputs, WorkflowBlockContext context, CancellationToken cancellationToken)
    {
        var node = context.NodeId!;
        var call = ledger.Record(node, context.ExecutionId, inputs, cancellationToken);
        ledger.Entered(node).Release();
        return (call, plan.Nodes.TryGetValue(node, out var wait) ? wait(call) : null);
    }

    public Task<WorkflowLeafAnswer> ExecuteOrWaitAsync(
        IReadOnlyDictionary<string, object?> inputs, WorkflowBlockContext context, CancellationToken cancellationToken)
    {
        var (call, wait) = Planned(inputs, context, cancellationToken);
        if (plan.Silent.Contains(context.NodeId!))
            return Task.FromResult<WorkflowLeafAnswer>(null!);
        WorkflowLeafAnswer answer = wait is null ? WorkflowLeafAnswer.Done(RecordingBlock.WithStartChain(RecordingBlock.Default(call), context)) : WorkflowLeafAnswer.Wait(wait);
        return Task.FromResult(answer);
    }

    public Task<IReadOnlyDictionary<string, object?>> ExecuteAsync(
        IReadOnlyDictionary<string, object?> inputs, WorkflowBlockContext context, CancellationToken cancellationToken)
    {
        var (call, wait) = Planned(inputs, context, cancellationToken);
        return wait is null ? Task.FromResult(RecordingBlock.WithStartChain(RecordingBlock.Default(call), context)) : throw Suspension(wait);
    }

    private WorkflowSuspendException Suspension(WorkflowWait wait)
    {
        switch (wait)
        {
            case WorkflowWaitTrigger { Check: null } trigger:
                return new WorkflowSuspendException(new SuspendResult(
                    WorkflowSuspensionKind.WaitForTrigger, JsonSerializer.Serialize(new WorkflowWaitForTriggerConfig(trigger.Keys), CoreJson.Info<WorkflowWaitForTriggerConfig>()), At(trigger.Timeout)));
            case WorkflowWaitTrigger { Check: { } check } trigger:
                return new WorkflowSuspendException(new SuspendResult(
                    WorkflowSuspensionKind.Predicate,
                    JsonSerializer.Serialize(new WorkflowPredicateWaitConfig(check.Input, trigger.Keys, trigger.HostJson is { } host ? JsonDocument.Parse(host).RootElement.Clone() : null), CoreJson.Info<WorkflowPredicateWaitConfig>()),
                    At(trigger.Timeout)));
            case WorkflowWaitRecheck recheck:
                return new WorkflowSuspendException(new SuspendResult(
                    WorkflowSuspensionKind.WaitTemplate,
                    JsonSerializer.Serialize(new WorkflowWaitTemplateConfig { Input = recheck.Check.Input }), At(recheck.Timeout)));
            case WorkflowWaitUntil until:
                return new WorkflowSuspendException(new SuspendResult(
                    WorkflowSuspensionKind.Sleep, JsonSerializer.Serialize(new WorkflowSleepConfig(until.DurationMs, until.Time), CoreJson.Info<WorkflowSleepConfig>()), until.Time));
            default:
                throw new InvalidOperationException("The wait plan holds a wait the test block does not know.");
        }
    }

    private DateTimeOffset At(TimeSpan? timeout) => clock.GetUtcNow() + (timeout ?? TimeSpan.FromDays(365));

    public IReadOnlyDictionary<string, object?> ResumedOutputs(JsonElement outcome, WorkflowBlockContext context)
    {
        var name = outcome.TryGetProperty("outcome", out var text) && text.ValueKind == JsonValueKind.String ? text.GetString() : "none";
        var data = outcome.TryGetProperty("data", out var carried) ? carried.GetRawText() : null;
        if (name == "timed_out" && plan.TimeoutFaults.TryGetValue(context.NodeId!, out var fault))
        {
            return fault switch
            {
                TimeoutFault.Throws => throw new InvalidOperationException("the test block cannot build the outputs of a timeout"),
                TimeoutFault.ReturnsNull => null!,
                TimeoutFault.ReturnsWhatTheGateRefuses => new Dictionary<string, object?> { ["Out"] = new object() },
                _ => throw new PersistedValueReadException(PortTerm.Atom("String"), "the test block cannot read its value"),
            };
        }

        if (data == "\"fault\"")
            throw new InvalidOperationException("the test block cannot build its outputs");
        if (data == "\"cancel\"")
            throw new OperationCanceledException("the test block gave up");
        if (data == "\"rethrow\"")
            throw new SubCanvasRethrowException("the test block rethrew while it built its outputs");
        if (data == "\"suspended\"")
            throw new SuspendedWorkflowException(new SuspendResult(WorkflowSuspensionKind.WaitForTrigger, "{}", DateTimeOffset.MaxValue), context.NodeId!, Guid.Empty, Guid.Empty, "{}");
        if (data == "\"unreadable\"")
            throw new PersistedValueReadException(PortTerm.Atom("String"), "the test block cannot read what it was given");
        if (outcome.TryGetProperty("value", out var scoped) && scoped.GetRawText() == "99")
            throw new OperationCanceledException("the test block gave up on a scope value");
        var outputs = new Dictionary<string, object?>
        {
            ["Out"] = $"{context.NodeId}({name}{(data is null ? "" : ":" + data)})",
            ["Outcome"] = name,
            ["Data"] = data ?? "",
        };
        if (data == "\"doc\"")
            outputs["Doc"] = JsonDocument.Parse("{\"a\":[1]}").RootElement.Clone();

        return RecordingBlock.WithStartChain(outputs, context);
    }
}
