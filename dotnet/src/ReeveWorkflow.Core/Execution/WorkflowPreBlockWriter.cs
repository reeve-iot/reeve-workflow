using ReeveWorkflow.Core.Compilation;
using ReeveWorkflow.Core.Hosting;

namespace ReeveWorkflow.Core.Execution;

internal sealed class WorkflowPreBlockWriter(WorkflowGraphWalk walk)
{
    private const int WritesBeforeRefusing = 3;

    private static readonly IReadOnlyDictionary<string, object?> NoVariables = new Dictionary<string, object?>();

    private WorkflowGraphExecutor Executor => walk.Executor;

    private WorkflowWalkScope Scope => walk.Scope;

    public WorkflowRunWrites? NotePosition(CompiledNode node)
    {
        if (Scope.StateExecutionId is not { } stateExecutionId || Executor.Transitions is not { TracksRunState: true })
            return null;

        var runWrites = WorkflowRunWrites.For(stateExecutionId, root: Scope.IsRoot);
        if (Scope.IsRoot)
        {
            runWrites.Root = new WorkflowRunWrites.RootPosition(
                walk.ExecutedOutputs, Scope.Compiled, node.NodeId, Scope.Compiled.InputNodeId, Scope.TriggerId,
                Scope.TriggerEnvelope, walk.Skips.Caught);
        }
        else
        {
            NoteThisLevel(node.NodeId);
        }

        return runWrites;
    }

    public async Task WriteAsync(CompiledNode node, WorkflowRunWrites? runWrites)
    {
        var repeatsNothing = Scope.IsRoot
            ? WorkflowIdempotence.Whole(Scope.Compiled, node, Executor.Blocks)
            : WorkflowIdempotence.Node(node.Shape.BlockTypeId, Executor.Blocks);
        var writeAt = DateTimeOffset.UtcNow;
        if (runWrites is null || !runWrites.ShouldWrite(Executor.WriteMode, repeatsNothing, Scope.IsRoot, writeAt))
            return;

        var stateExecutionId = Scope.StateExecutionId!.Value;
        var (checkpoint, carriesAPosition) = Scope.IsRoot ? (RootCheckpoint(node, runWrites), false) : NestedCheckpoint(runWrites);
        var mustLand = (Scope.IsRoot || carriesAPosition) && !repeatsNothing && runWrites.Recoverable
            && Executor.WriteMode.Kind != RunStateWriteModeKind.Heartbeat;
        var preBlock = new WorkflowPreBlockState(
            stateExecutionId, Scope.WorkflowId, node.NodeId, node.Shape.BlockTypeId,
            checkpoint is null ? WorkflowExecutionHelpers.BuildVariablesSnapshot(walk.ExecutedOutputs) : NoVariables)
        {
            CheckpointJson = checkpoint
        };

        var written = await LandAsync(preBlock, mustLand).ConfigureAwait(false);
        if (written == PreBlockWrite.Lost)
            throw new WorkflowRunOwnershipLostException(stateExecutionId, node.NodeId,
                await Executor.Transitions!.ExplainLossAsync(
                    stateExecutionId, WorkflowRunStateStatus.Running, Scope.CancellationToken).ConfigureAwait(false));

        if (written == PreBlockWrite.Written)
            runWrites.Wrote(writeAt, Scope.IsRoot ? checkpoint : null, namesEntry: checkpoint is not null);
        else if (mustLand)
            throw new WorkflowCheckpointNotWrittenException(stateExecutionId, node.NodeId);
    }

    private async Task<PreBlockWrite> LandAsync(WorkflowPreBlockState preBlock, bool mustLand)
    {
        var transitions = Executor.Transitions!;
        var written = await transitions.WritePreBlockStateAsync(preBlock, Scope.CancellationToken).ConfigureAwait(false);
        for (var retry = 1; written == PreBlockWrite.NotWritten && mustLand && retry < WritesBeforeRefusing; retry++)
        {
            await Task.Delay(TimeSpan.FromMilliseconds(100 * retry), Scope.CancellationToken).ConfigureAwait(false);
            written = await transitions.WritePreBlockStateAsync(preBlock, Scope.CancellationToken).ConfigureAwait(false);
        }

        return written;
    }

    private string? RootCheckpoint(CompiledNode node, WorkflowRunWrites runWrites) =>
        WorkflowRunCheckpoint.BuildCached(
            walk.ExecutedOutputs, Scope.Compiled, node.NodeId, Scope.ExecutionId, Scope.StateExecutionId!.Value,
            Scope.Compiled.InputNodeId, Scope.TriggerId, Scope.TriggerEnvelope, Executor.WriteMode,
            walk.Skips.Caught ? WorkflowRunCheckpoint.SkippedANode : null, Executor.Options.MaxCheckpointBytes,
            continuationJson: null, runWrites.OutputFragments);

    private (string? Checkpoint, bool CarriesAPosition) NestedCheckpoint(WorkflowRunWrites runWrites)
    {
        if (Executor.WriteMode.Kind == RunStateWriteModeKind.Heartbeat
            || runWrites.Root is not { } root
            || WorkflowRunFrames.Checkpointed(WorkflowRunFrames.Current, Executor.Options.MaxCheckpointBytes) is not { } continuation)
        {
            return (runWrites.LastCheckpoint, false);
        }

        return (WorkflowRunCheckpoint.BuildCached(
            root.ExecutedOutputs, root.Walk, root.NodeInFlight, Scope.ExecutionId, Scope.StateExecutionId!.Value,
            root.InputNodeId, root.TriggerId, root.TriggerEnvelope, Executor.WriteMode,
            root.SkipPolicyCaught ? WorkflowRunCheckpoint.SkippedANode : null, Executor.Options.MaxCheckpointBytes,
            continuation, runWrites.OutputFragments), true);
    }

    private void NoteThisLevel(string nodeId)
    {
        var frames = WorkflowRunFrames.Current;
        if (frames.Count == 0)
            return;
        var noted = frames.ToArray();
        noted[^1] = noted[^1] with { PreviousOutputs = walk.ExecutedOutputs, NodeInFlight = nodeId };
        WorkflowRunFrames.Swap(noted);
    }
}
