using ReeveWorkflow.Core.Model;

namespace ReeveWorkflow.Core.Hosting;

/// <summary>Where a machine run is in the lifecycle its row records.</summary>
public enum MachineRunState
{
    /// <summary>Not decided against the workflow's budget yet: a run <see cref="IMachineRunStore.AdmitAsync"/> stored, or the state a start came from. <see cref="IMachineRunStore.StartAsync(MachineRunAdmission, DateTimeOffset, Func{MachineRunSnapshot, MachineRunHistory}, CancellationToken)"/> stores no run in it.</summary>
    Admitted,

    /// <summary>Decided to wait for a place, in admission order.</summary>
    Queued,

    /// <summary>A Restart start that waits for the runs it supersedes to let go of their places.</summary>
    RestartPending,

    /// <summary>Holds a place and walks.</summary>
    Running,

    /// <summary>Waits for something; see <see cref="MachineRunParkedKind"/>.</summary>
    Parked,

    /// <summary>Ended; see <see cref="MachineRunOutcome"/>.</summary>
    Finished,
}

/// <summary>What a parked run waits for.</summary>
public enum MachineRunParkedKind
{
    /// <summary>A time. The run keeps its place.</summary>
    Sleep,

    /// <summary>A delivery to one of its wait keys. The run holds no place.</summary>
    Trigger,

    /// <summary>A condition asked again when it is due. The run holds no place.</summary>
    Recheck,
}

/// <summary>How a finished run ended.</summary>
public enum MachineRunOutcome
{
    /// <summary>The run completed.</summary>
    Completed,

    /// <summary>The run failed.</summary>
    Failed,

    /// <summary>The run was cancelled.</summary>
    Cancelled,

    /// <summary>The run's deadline came first.</summary>
    TimedOut,
}

/// <summary>Why the budget refused a start.</summary>
public enum MachineRunRefusal
{
    /// <summary>The start was skipped.</summary>
    Skipped,

    /// <summary>The start was dropped because the workflow's places and queue were full.</summary>
    Dropped,

    /// <summary>The start was refused as an error, as the workflow's overflow behaviour says.</summary>
    Errored,
}

/// <summary>What the front door hands to <see cref="IMachineRunStore.StartAsync(MachineRunAdmission, DateTimeOffset, Func{MachineRunSnapshot, MachineRunHistory}, CancellationToken)"/>: the columns of the run's row, its first image and its pins.</summary>
/// <param name="ExecutionId">The run's id.</param>
/// <param name="WorkflowId">The workflow it runs.</param>
/// <param name="Image">The run image as UTF-8 JSON; stored byte for byte.</param>
/// <param name="HistoryCursorJson">The history cursor to start from, opaque to the store.</param>
/// <param name="OwnerUserId">The run's owner.</param>
/// <param name="AutomationId">The automation that fired it, or null.</param>
/// <param name="StartKind">The door the run came in by.</param>
/// <param name="TraceMode">The trace mode of its history.</param>
/// <param name="RecordLogEntries">Whether its log entries are recorded.</param>
/// <param name="AdmittedAt">When it was admitted.</param>
/// <param name="PinnedVersions">The workflow versions the image pins, which the store keeps in the run's row; at least one, none repeated.</param>
public sealed record MachineRunAdmission(
    Guid ExecutionId, Guid WorkflowId, byte[] Image, string HistoryCursorJson,
    Guid OwnerUserId, Guid? AutomationId, WorkflowStartKind StartKind, WorkflowTraceMode TraceMode, bool RecordLogEntries,
    DateTimeOffset AdmittedAt, IReadOnlyList<MachineRunPin> PinnedVersions);

/// <summary>One workflow version a run's image pins.</summary>
/// <param name="WorkflowId">The workflow.</param>
/// <param name="VersionId">The version of it the run was started with.</param>
public sealed record MachineRunPin(Guid WorkflowId, Guid VersionId);

/// <summary>An unfinished run that pins a workflow version, as <see cref="IMachineRunStore.FindPinnedAsync"/> finds it.</summary>
/// <param name="ExecutionId">The run.</param>
/// <param name="WorkflowId">The pinned workflow.</param>
/// <param name="VersionId">The pinned version of it.</param>
public sealed record MachineRunPinned(Guid ExecutionId, Guid WorkflowId, Guid VersionId);

/// <summary>A run's row without its image and history cursor, cheap to list.</summary>
/// <param name="ExecutionId">The run's id.</param>
/// <param name="WorkflowId">The workflow it runs.</param>
/// <param name="State">Where it is.</param>
/// <param name="ParkedKind">What it waits for while <see cref="MachineRunState.Parked"/>, otherwise null.</param>
/// <param name="Outcome">How it ended while <see cref="MachineRunState.Finished"/>, otherwise null.</param>
/// <param name="Revision">The row's ETag: moved by one at every change.</param>
/// <param name="WaitSequence">The number of the run's current or last park.</param>
/// <param name="AdmissionOrder">The order runs were admitted in; the queue order.</param>
/// <param name="OwnerUserId">The run's owner.</param>
/// <param name="AutomationId">The automation that fired it, or null.</param>
/// <param name="StartKind">The door the run came in by.</param>
/// <param name="TraceMode">The trace mode of its history.</param>
/// <param name="RecordLogEntries">Whether its log entries are recorded.</param>
/// <param name="AdmittedAt">When it was admitted.</param>
/// <param name="GrantedAt">When it was first granted a place, or null.</param>
/// <param name="FinishedAt">When it ended, or null.</param>
public sealed record MachineRunRow(
    Guid ExecutionId, Guid WorkflowId, MachineRunState State, MachineRunParkedKind? ParkedKind, MachineRunOutcome? Outcome,
    long Revision, long WaitSequence, long AdmissionOrder,
    Guid OwnerUserId, Guid? AutomationId, WorkflowStartKind StartKind, WorkflowTraceMode TraceMode, bool RecordLogEntries,
    DateTimeOffset AdmittedAt, DateTimeOffset? GrantedAt, DateTimeOffset? FinishedAt)
{
    /// <summary>When the row was last changed.</summary>
    public DateTimeOffset UpdatedAt { get; init; }

    /// <summary>The version of the run's own workflow it was started with; null when the pins name no version of the run's own workflow and for older rows.</summary>
    public Guid? RootVersionId { get; init; }
}

/// <summary>Which runs <see cref="IMachineRunStore.ListAsync"/> answers, and which page of them. A filter left null does not filter, and the filters that are set all have to match.</summary>
public sealed record MachineRunQuery
{
    /// <summary>The largest <see cref="PageSize"/>.</summary>
    public const int MaxPageSize = 1000;

    /// <summary>Only runs of this workflow.</summary>
    public Guid? WorkflowId { get; init; }

    /// <summary>Only runs in one of these statuses.</summary>
    public MachineRunStatuses? Statuses { get; init; }

    /// <summary>Only these runs; an empty collection matches nothing.</summary>
    public IReadOnlyCollection<Guid>? ExecutionIds { get; init; }

    /// <summary>Only runs admitted at this instant or later; the history calls the instant of admission the run's start.</summary>
    public DateTimeOffset? StartedFrom { get; init; }

    /// <summary>Only runs admitted at this instant or earlier.</summary>
    public DateTimeOffset? StartedUntil { get; init; }

    /// <summary>The page, counted from 1.</summary>
    public int Page { get; init; } = 1;

    /// <summary>The runs a page holds, 1 to <see cref="MaxPageSize"/>.</summary>
    public int PageSize { get; init; } = 50;
}

/// <summary>A choice of statuses. A run matches when it is in any of them; with all three empty nothing matches.</summary>
public sealed record MachineRunStatuses
{
    /// <summary>Runs in one of these states.</summary>
    public IReadOnlyCollection<MachineRunState> States { get; init; } = [];

    /// <summary>Parked runs waiting for one of these.</summary>
    public IReadOnlyCollection<MachineRunParkedKind> ParkedKinds { get; init; } = [];

    /// <summary>Finished runs that ended with one of these.</summary>
    public IReadOnlyCollection<MachineRunOutcome> Outcomes { get; init; } = [];
}

/// <summary>One page of runs, the latest admitted first and, among runs admitted at one instant, the greater execution id first.</summary>
/// <param name="Rows">The page's rows.</param>
/// <param name="HasMore">Whether a later page holds any run.</param>
public sealed record MachineRunPage(IReadOnlyList<MachineRunRow> Rows, bool HasMore);

/// <summary>A run's row with its image and history cursor.</summary>
/// <param name="Row">The row.</param>
/// <param name="Image">The image as UTF-8 JSON, exactly as stored.</param>
/// <param name="HistoryCursorJson">The history cursor, opaque to the store.</param>
public sealed record MachineRunSnapshot(MachineRunRow Row, byte[] Image, string HistoryCursorJson);

/// <summary>What one commit adds to the history and the cursor to store after it.</summary>
/// <param name="Batch">The rows to stage.</param>
/// <param name="CursorJson">The cursor to store with the run.</param>
public sealed record MachineRunHistory(WorkflowHistoryBatch Batch, string CursorJson);

/// <summary>Where a commit moves the run: <see cref="Running"/>, <see cref="Parked"/> or <see cref="Finished"/>.</summary>
public abstract record MachineRunTarget
{
    private MachineRunTarget()
    {
    }

    /// <summary>The run holds a place and walks.</summary>
    public sealed record Running : MachineRunTarget;

    /// <summary>The run waits. <paramref name="Keys"/> are the wait keys a delivery finds it by: none for a sleep, at least one for a trigger.</summary>
    public sealed record Parked(MachineRunParkedKind Kind, IReadOnlyList<string> Keys) : MachineRunTarget;

    /// <summary>The run ended with <paramref name="Outcome"/>.</summary>
    public sealed record Finished(MachineRunOutcome Outcome) : MachineRunTarget;
}

/// <summary>One lifecycle change of a run: the image, where the run goes, and the history it adds, written in one transaction.</summary>
/// <param name="ExecutionId">The run.</param>
/// <param name="ExpectedRevision">The revision the writer read; a different stored revision is a conflict.</param>
/// <param name="Image">The new image as UTF-8 JSON.</param>
/// <param name="Target">Where the run goes.</param>
/// <param name="History">What the commit adds to the history, or null.</param>
/// <param name="Now">The instant of the change.</param>
public sealed record MachineRunCommit(
    Guid ExecutionId, long ExpectedRevision, byte[] Image, MachineRunTarget Target, MachineRunHistory? History, DateTimeOffset Now)
{
    /// <summary>Creates the commit of a writer that holds the run's row, which saves the store from reading it.</summary>
    /// <param name="current">The row as the store last answered it; its revision is the expected one.</param>
    /// <param name="image">The new image as UTF-8 JSON.</param>
    /// <param name="target">Where the run goes.</param>
    /// <param name="history">What the commit adds to the history, or null.</param>
    /// <param name="now">The instant of the change.</param>
    public MachineRunCommit(MachineRunRow current, byte[] image, MachineRunTarget target, MachineRunHistory? history, DateTimeOffset now)
        : this((current ?? throw new ArgumentNullException(nameof(current))).ExecutionId, current.Revision, image, target, history, now) =>
        Current = current;

    /// <summary>The run's row as the writer holds it, or null when the store has to read it.</summary>
    public MachineRunRow? Current { get; }

    /// <summary>Whether the commit may wake a run parked on a trigger or a recheck, which takes the workflow's budget lock before the run's. True unless set. A writer that read the run as running may set false; such a commit that turns out to be a wake is refused with <see cref="MachineRunStoreRules.TransitionInvalid"/>.</summary>
    public bool MayWake { get; init; } = true;
}

/// <summary>One delivery target found in the wait index.</summary>
/// <param name="ExecutionId">The parked run.</param>
/// <param name="WorkflowId">Its workflow.</param>
/// <param name="Key">The wait key that matched.</param>
/// <param name="WaitSequence">The park the key belongs to.</param>
public sealed record MachineRunWaiter(Guid ExecutionId, Guid WorkflowId, string Key, long WaitSequence);
