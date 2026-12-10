using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using ReeveWorkflow.Core.Compilation;
using ReeveWorkflow.Core.Model;

namespace ReeveWorkflow.Core.Execution;

internal sealed class WorkflowWalkParking(WorkflowGraphWalk walk)
{
    private const int RelinkedPayloadMarginBytes = 64;

    private sealed record ParkedPosition(
        Dictionary<string, IReadOnlyDictionary<string, object?>> ExecutedOutputs,
        CompiledWalk Walk,
        string? InputNodeId,
        Guid? TriggerId,
        TriggerEnvelope? TriggerEnvelope,
        string? Continuation,
        string? RootNodeInFlight)
    {
        public static ParkedPosition Inside(WorkflowRunWrites.RootPosition root, string continuation) =>
            new(root.ExecutedOutputs, root.Walk, root.InputNodeId, root.TriggerId, root.TriggerEnvelope, continuation, root.NodeInFlight);

        public string Payload() => WorkflowExecutionHelpers.BuildSuspensionStatePayload(
            ExecutedOutputs, Walk, TriggerId, TriggerEnvelope, InputNodeId, Continuation, RootNodeInFlight);
    }

    private WorkflowGraphExecutor Executor => walk.Executor;

    private WorkflowWalkScope Scope => walk.Scope;

    private ParkedPosition ThisCanvas => new(
        walk.ExecutedOutputs, Scope.Compiled, Scope.Compiled.InputNodeId, Scope.TriggerId, Scope.TriggerEnvelope, null, null);

    public void ParkSleepIfDue(WorkflowNodeRun run, DateTimeOffset? resumedWakeUpAt)
    {
        if (!Scope.MayParkSleep || walk.Skips.Caught || run.Inputs.Refusal is not null
            || SleepToPark(run, resumedWakeUpAt) is not { } sleep)
        {
            return;
        }

        walk.Journal.Log(run.Node, LogEntryLevel.Info,
            $"Block '{run.Factory.DisplayName}' parked the run for {sleep.Config.DurationMs} ms.");
        var recordedStep = walk.Journal.SuspendedStep(run, DateTimeOffset.UtcNow, 0);

        throw new SuspendedWorkflowException(
            new SuspendResult(WorkflowSuspensionKind.Sleep,
                JsonSerializer.Serialize(sleep.Config, CoreJson.Info<WorkflowSleepConfig>()), sleep.Config.WakeAtUtc),
            run.Node.NodeId, Scope.ExecutionId, Scope.WorkflowId, sleep.StatePayloadJson)
        {
            RecordedStep = recordedStep
        };
    }

    public SuspendedWorkflowException Parked(WorkflowNodeRun run, WorkflowSuspendException suspension)
    {
        var position = Scope.IsRoot ? ThisCanvas : NestedPositionOrRefuse(run.Node);

        var endedAt = DateTimeOffset.UtcNow;
        var durationMs = run.MillisecondsUntil(endedAt);

        walk.Journal.Log(run.Node, LogEntryLevel.Info, $"Block '{run.Factory.DisplayName}' requested suspension.");
        var recordedStep = walk.Journal.SuspendedStep(run, endedAt, durationMs);

        return new SuspendedWorkflowException(
            suspension.SuspendResult, run.Node.NodeId, Scope.ExecutionId, Scope.WorkflowId, position.Payload())
        {
            RecordedStep = recordedStep
        };
    }

    private ParkedPosition NestedPositionOrRefuse(CompiledNode node)
    {
        var frames = WorkflowRunFrames.Current;
        var root = Scope.StateExecutionId.HasValue ? WorkflowRunWrites.Find(Scope.StateExecutionId.Value)?.Root : null;
        if (WorkflowRunFrames.ContainerThatCannotBeReentered(frames) is { } refusing)
        {
            throw new SubCanvasRethrowException(
                $"Block '{node.NodeId}' ({node.Shape.BlockTypeId}) requested a wait inside '{refusing}', which does "
                + "more than drive its sub-canvases, so nothing can put the run back where it was. Move "
                + "the wait out of that block, or have that block declare that it only drives its "
                + "sub-canvases.");
        }

        if (WorkflowRunFrames.Checkpointed(frames, Executor.Options.MaxSuspendPayloadBytes) is not { } continuation || root is null)
        {
            throw new SubCanvasRethrowException(
                $"Block '{node.NodeId}' ({node.Shape.BlockTypeId}) requested a wait inside a sub-canvas, and this run "
                + "keeps no position to put it back into. A run whose row this host does not track is "
                + "parked only on the root canvas.");
        }

        return ParkedPosition.Inside(root, continuation);
    }

    private (WorkflowSleepConfig Config, string StatePayloadJson)? SleepToPark(WorkflowNodeRun run, DateTimeOffset? resumedWakeUpAt)
    {
        if (!MayPark(run.Node)
            || SleepDurationMs(run.Inputs.Bound) is not { } durationMs
            || WakeAt(durationMs, resumedWakeUpAt) is not { } wakeAtUtc
            || SleepPosition() is not { } position
            || PayloadOrNothing(position, run.Node) is not { } payload)
        {
            return null;
        }

        if (Encoding.UTF8.GetByteCount(payload) + RelinkedPayloadMarginBytes > Executor.Options.MaxSuspendPayloadBytes)
            return null;

        return (new WorkflowSleepConfig(durationMs, wakeAtUtc), payload);
    }

    private bool MayPark(CompiledNode node) =>
        Executor.Options.ParkSleepWhenAtLeast is not null
        && Executor.SleepRunner is not null
        && Executor.Options.DurableSleepBlockTypeIds.Contains(node.Shape.BlockTypeId)
        && Scope.DebugHook is null
        && Scope.StateExecutionId is not null
        && node.Passthrough is not { Count: > 0 };

    private static long? SleepDurationMs(IReadOnlyDictionary<string, object?> inputs)
    {
        try
        {
            var durationMs = WorkflowExecutionHelpers.ResolveSleepDurationMs(inputs);
            return durationMs < 0 ? null : durationMs;
        }
        catch (Exception ex) when (ex is ArgumentException or OverflowException)
        {
            return null;
        }
    }

    private DateTimeOffset? WakeAt(long durationMs, DateTimeOffset? resumedWakeUpAt)
    {
        var now = DateTimeOffset.UtcNow;
        DateTimeOffset wakeAtUtc;
        try
        {
            wakeAtUtc = resumedWakeUpAt ?? WorkflowExecutionHelpers.SleepEnd(now, durationMs);
        }
        catch (OverflowException)
        {
            return null;
        }

        return wakeAtUtc - now < Executor.Options.ParkSleepWhenAtLeast!.Value ? null : wakeAtUtc;
    }

    private ParkedPosition? SleepPosition()
    {
        if (Scope.IsRoot)
            return ThisCanvas;

        var root = WorkflowRunWrites.Find(Scope.StateExecutionId!.Value)?.Root;
        if (root is null
            || WorkflowRunFrames.Checkpointed(WorkflowRunFrames.Current, Executor.Options.MaxSuspendPayloadBytes) is not { } continuation)
        {
            return null;
        }

        return ParkedPosition.Inside(root, continuation);
    }

    private string? PayloadOrNothing(ParkedPosition position, CompiledNode node)
    {
        try
        {
            return position.Payload();
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            if (Executor.FirstUnserialisablePark())
                Executor.Loggers.Definition.LogWarning(ex, "Node '{NodeId}' sleeps in the process: the run's outputs cannot be stored to park it. "
                    + "Later sleeps that cannot park for this reason are not logged.", node.NodeId);
            return null;
        }
    }
}
