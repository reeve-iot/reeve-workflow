using System.Text.Json;
using ReeveWorkflow.Core.Execution;
using ReeveWorkflow.Core.Model;

namespace ReeveWorkflow.Machine;

internal sealed class MachineHistoryProjector(MachineHistoryCursor start, MachineHistoryOptions options)
{
    private readonly List<WorkflowExecutionStep> steps = [];
    private readonly List<WorkflowExecutionLogEntry> entries = [];
    private MachineHistoryCursor cursor = start;
    private WorkflowExecutionLog? opened;
    private int? attempt;
    private WorkflowHistoryEnding? ending;

    public MachineHistoryResult Result() =>
        new(new WorkflowHistoryBatch(cursor.ExecutionId, opened, attempt, ending, steps, entries), cursor);

    public void Apply(MachineEvent machineEvent)
    {
        if (machineEvent is RunStarted started)
        {
            Begin(started);
            return;
        }

        var afterWait = Enter(machineEvent);
        switch (machineEvent)
        {
            case NodeWoke woke when !afterWait:
                throw Refuse(MachineHistoryRules.WakeWithoutWait, $"The run woke the node at '{woke.Node}', and no node of it waits.");
            case NodeWoke or NodeStarted or CallEntered:
                break;
            case NodeWaiting waiting:
                cursor = cursor with { Waiting = true, Resuming = waiting.Spec is not RunImageWaitSleep };
                break;
            case NodeLogged logged:
                Log(logged);
                break;
            case NodeFinished finished:
                Step(finished);
                break;
            case RunFinished finished:
                Finish(finished);
                break;
            default:
                throw Refuse(MachineHistoryRules.EventUnknown, $"The history does not know the event type {machineEvent.GetType().Name}.");
        }
    }

    public void CloseFromRetry()
    {
        if (cursor.Ended)
            throw Refuse(MachineHistoryRules.RunEnded, "The run's history is already closed.");
        if (cursor.Parked)
            throw Refuse(MachineHistoryRules.RunParked,
                "The run has waited, so the core ends it with events of its own. Close a run from the ending of its last attempt only when it never waited.");
        if (cursor.RetryEnding is not { } remembered)
            throw Refuse(MachineHistoryRules.NoEndingToClose,
                "The run is closed from the ending of its last attempt, and no attempt of it ended with a retry pending. Only the cancel before the next attempt of a run that never parked ends a run this way.");
        ending = new WorkflowHistoryEnding(remembered.Status, remembered.At, remembered.Message, null);
        cursor = cursor with { Ended = true, RetryEnding = null };
    }

    public void CloseWithFailure(MachineFailure failure, DateTimeOffset at)
    {
        if (cursor.Ended)
            throw Refuse(MachineHistoryRules.RunEnded, "The run's history is already closed.");
        ending = new WorkflowHistoryEnding(WorkflowExecutionStatus.Failed, at, WorkflowNodeFailureRules.CutMessage(failure.Message), null);
        cursor = cursor with { Ended = true, RetryEnding = null, Waiting = false, Resuming = false };
    }

    private void Begin(RunStarted started)
    {
        if (cursor.Ended)
            throw Refuse(MachineHistoryRules.RunEnded, "An attempt begins after the run's history was closed.");
        if (started.Attempt != cursor.Attempt + 1 || started.Attempt > 1 && cursor.RetryEnding is null)
            throw Refuse(MachineHistoryRules.AttemptOutOfOrder,
                $"Attempt {started.Attempt} begins, and the run is at attempt {cursor.Attempt}"
                + (started.Attempt > 1 ? " and has no attempt that ended for a retry." : "."));
        if (started.Attempt == 1)
            OpenRun(started);
        else
            NextAttempt(started);
    }

    private void OpenRun(RunStarted started)
    {
        opened = new WorkflowExecutionLog(
            started.ExecutionId, options.AutomationId, started.WorkflowId, started.VersionId, started.TriggerId, WorkflowExecutionStatus.Running,
            started.StartedAt, 1, options.OwnerUserId, MachineHistoryJson.Chain(started.StartChain), options.StartKind);
        cursor = cursor with { ExecutionId = started.ExecutionId, Attempt = 1 };
    }

    private void NextAttempt(RunStarted started)
    {
        if (started.ExecutionId != cursor.ExecutionId)
            throw Refuse(MachineHistoryRules.RunMismatch,
                $"Attempt {started.Attempt} is of execution {started.ExecutionId}, and the history follows execution {cursor.ExecutionId}.");
        attempt = started.Attempt;
        cursor = cursor with { Attempt = started.Attempt, RetryEnding = null, Waiting = false, Resuming = false, SegmentSteps = 0, SegmentEntries = 0 };
    }

    private bool Enter(MachineEvent machineEvent)
    {
        if (cursor.Ended)
            throw Refuse(MachineHistoryRules.RunEnded, $"An event of attempt {machineEvent.Attempt} arrives after the run's history was closed.");
        if (cursor.Attempt == 0 || machineEvent.Attempt != cursor.Attempt)
            throw Refuse(MachineHistoryRules.AttemptMismatch,
                $"An event of attempt {machineEvent.Attempt} arrives, and the run is at attempt {cursor.Attempt}.");
        if (cursor.RetryEnding is not null)
            throw Refuse(MachineHistoryRules.RetryPending, $"An event of attempt {machineEvent.Attempt} arrives while the run waits for its next attempt to begin.");
        var afterWait = cursor.Waiting;
        if (cursor.Resuming)
            cursor = cursor with { Resuming = false, Parked = true, SegmentSteps = 0, SegmentEntries = 0 };
        cursor = cursor with { Waiting = false };
        return afterWait;
    }

    private void Log(NodeLogged logged)
    {
        if (!options.RecordLogEntries || cursor.Parked || !Admits(cursor.SegmentEntries, logged.Level == LogEntryLevel.Error))
            return;
        entries.Add(new WorkflowExecutionLogEntry(
            Guid.NewGuid(), cursor.ExecutionId, logged.Node.NodeId, logged.BlockTypeId, logged.Level, logged.Message, null, logged.IterationIndex,
            logged.CallStackJson, logged.At, cursor.Attempt));
        cursor = cursor with { SegmentEntries = cursor.SegmentEntries + 1 };
    }

    private void Step(NodeFinished finished)
    {
        var carriesError = !string.IsNullOrEmpty(finished.Error?.ErrorJson);
        if (options.TraceMode == WorkflowTraceMode.None && !carriesError
            || !Admits(cursor.SegmentSteps, finished.Status == WorkflowExecutionStepStatus.Failed || carriesError))
            return;
        var full = options.TraceMode == WorkflowTraceMode.Full;
        steps.Add(new WorkflowExecutionStep(
            Guid.NewGuid(), cursor.ExecutionId, finished.Node.NodeId, finished.BlockTypeId, finished.StartedAt, finished.EndedAt, finished.DurationMs,
            finished.Status, cursor.NextSortOrder, full ? MachineHistoryJson.Map(finished.Inputs) : null, full ? Payload(finished.Outputs) : null,
            finished.Error?.Message, finished.Error?.StackTrace, finished.Error?.ErrorJson, cursor.Attempt)
        {
            CallStackJson = finished.CallStackJson,
        });
        cursor = cursor with { NextSortOrder = cursor.NextSortOrder + 1, SegmentSteps = cursor.SegmentSteps + 1 };
    }

    private void Finish(RunFinished finished)
    {
        if (finished.WillRetry)
        {
            cursor = cursor with { RetryEnding = new MachineHistoryEnding(finished.Status, finished.Message, finished.At) };
            return;
        }

        var outputs = finished.Status == WorkflowExecutionStatus.Succeeded ? Payload(finished.Outputs) : null;
        ending = new WorkflowHistoryEnding(finished.Status, finished.At, finished.Message, outputs);
        cursor = cursor with { Ended = true };
    }

    private string? Payload(IReadOnlyDictionary<string, JsonElement>? values) =>
        values is null
            ? null
            : PayloadSanitizer.SerializeAndSanitize(values.ToDictionary(entry => entry.Key, entry => (object?)entry.Value), options.MaxPayloadValueBytes);

    private bool Admits(int recorded, bool carriesAnError) => recorded < (carriesAnError ? 2L * options.MaxRecordedSteps : options.MaxRecordedSteps);

    private static MachineHistoryException Refuse(string code, string message) => new(code, message);
}
