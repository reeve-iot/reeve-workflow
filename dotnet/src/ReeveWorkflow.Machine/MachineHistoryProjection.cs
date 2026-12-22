using System.Diagnostics.CodeAnalysis;
using ReeveWorkflow.Core.Model;

namespace ReeveWorkflow.Machine;

/// <summary>What one commit adds to the history, and the cursor for the next one.</summary>
/// <param name="Batch">The rows to stage: the run's row when it opens or changes, and the steps and log entries of the commit.</param>
/// <param name="Cursor">The cursor to store with the run and hand to the next commit.</param>
[Experimental("RWMACHINE001")]
public sealed record MachineHistoryResult(WorkflowHistoryBatch Batch, MachineHistoryCursor Cursor);

/// <summary>Turns the events of a commit into the rows of the 1.x history tables: the run's row, its steps and its node log entries. It does no I/O; a writer stages the rows in the transaction that holds the run's image.
/// <para>A run has one row, whose id is its execution id, for every attempt; the steps and entries carry their attempt number, and the steps' sort order counts across the whole run. <see cref="RunStarted"/> of the first attempt opens the row as running;
/// <see cref="RunFinished"/> with <see cref="RunFinished.WillRetry"/> false ends it as the 1.x executor ends a run (status, completion time, the message as the error message, the outputs of a succeeded run as 1.x serializes them, and no failure reason, which 1.x sets only for a start it refused);
/// one with it true leaves the row running and the cursor remembers the ending.</para>
/// <para>A step is written for every <see cref="NodeFinished"/> the options' trace mode admits: with <see cref="WorkflowTraceMode.None"/> only one that carries an error; with <see cref="WorkflowTraceMode.Full"/> also its inputs, as they are, and its outputs, cut as 1.x cuts them.
/// A node is named by its own id (<see cref="MachineNodePath.NodeId"/>), a node of a callee included, as 1.x names a node inside a container; the callee's steps and entries sit under the root run's row, and its steps and entries tell callees apart by their call stack. <see cref="NodeWaiting"/> writes no step: the node writes one when it wakes. <see cref="NodeStarted"/> and <see cref="CallEntered"/> write nothing.</para>
/// <para>The count of steps and of entries that <see cref="MachineHistoryOptions.MaxRecordedSteps"/> bounds restarts at each attempt and when a wait that parks the run ends, as the 1.x executor's does at a start and at a resume. A durable sleep is not such a wait: 1.x sleeps in process when it records log entries. A log entry is recorded only while
/// <see cref="MachineHistoryOptions.RecordLogEntries"/> is true and the run has never parked, as 1.x records none from a resumed segment.</para></summary>
[Experimental("RWMACHINE001")]
public static class MachineHistoryProjection
{
    /// <summary>Projects the events of one commit.</summary>
    /// <param name="events">The events of the commit, in the order the core emitted them.</param>
    /// <param name="cursor">The cursor the previous commit returned, or <see cref="MachineHistoryCursor.Initial"/> for the commit that starts the run.</param>
    /// <param name="options">What to record.</param>
    /// <exception cref="MachineHistoryException">The events or the cursor do not fit: a defect of the driver. The code is one of <see cref="MachineHistoryRules"/>; nothing is returned.</exception>
    /// <exception cref="ArgumentOutOfRangeException">The options' limits are not positive.</exception>
    public static MachineHistoryResult Project(IEnumerable<MachineEvent> events, MachineHistoryCursor cursor, MachineHistoryOptions options)
    {
        ArgumentNullException.ThrowIfNull(events);
        var projector = Projector(cursor, options);
        foreach (var machineEvent in events)
            projector.Apply(machineEvent ?? throw new ArgumentException("An event is null.", nameof(events)));
        return projector.Result();
    }

    /// <summary>Closes a run that a cancel ended before its next attempt began, as the last attempt ended, at the instant it ended: the driver calls it when <see cref="MachineCore.Decide"/> answers <see cref="Finished"/> and the core emitted no final <see cref="RunFinished"/>.</summary>
    /// <param name="cursor">The cursor the last commit returned.</param>
    /// <param name="options">What to record.</param>
    /// <exception cref="MachineHistoryException"><see cref="MachineHistoryRules.NoEndingToClose"/>: the last attempt did not end with a retry pending. <see cref="MachineHistoryRules.RunEnded"/>: the run was closed already. <see cref="MachineHistoryRules.RunParked"/>: the run has waited.</exception>
    public static MachineHistoryResult CloseAfterCancel(MachineHistoryCursor cursor, MachineHistoryOptions options)
    {
        var projector = Projector(cursor, options);
        projector.CloseFromRetry();
        return projector.Result();
    }

    /// <summary>Ends the row of a run that the driver ends by name, as failed with <paramref name="failure"/>'s message, cut to the 2000 characters the row holds, at <paramref name="at"/>, from any state that is not ended: an attempt running, a node waiting, an attempt that a retry follows. It writes no step.</summary>
    /// <param name="cursor">The cursor the last commit returned.</param>
    /// <param name="options">What to record.</param>
    /// <param name="failure">Why the run is ended.</param>
    /// <param name="at">The instant the run is ended at.</param>
    /// <exception cref="MachineHistoryException"><see cref="MachineHistoryRules.RunEnded"/>: the run was closed already.</exception>
    public static MachineHistoryResult CloseWithFailure(MachineHistoryCursor cursor, MachineHistoryOptions options, MachineFailure failure, DateTimeOffset at)
    {
        ArgumentNullException.ThrowIfNull(failure);
        var projector = Projector(cursor, options);
        projector.CloseWithFailure(failure, at);
        return projector.Result();
    }

    private static MachineHistoryProjector Projector(MachineHistoryCursor cursor, MachineHistoryOptions options)
    {
        ArgumentNullException.ThrowIfNull(cursor);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentOutOfRangeException.ThrowIfLessThan(options.MaxRecordedSteps, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(options.MaxPayloadValueBytes, 1);
        return new MachineHistoryProjector(cursor, options);
    }
}
