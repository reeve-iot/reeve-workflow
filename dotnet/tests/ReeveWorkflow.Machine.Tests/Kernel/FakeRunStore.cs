using ReeveWorkflow.Core.Hosting;
using ReeveWorkflow.Core.Model;

namespace ReeveWorkflow.Machine.Tests.Kernel;

internal sealed class FakeRunStore(List<string>? journal = null) : IMachineRunStore
{
    private readonly Dictionary<Guid, Stored> runs = [];
    private long order;

    public List<WorkflowHistoryBatch> Batches { get; } = [];

    public List<MachineRunCommit> Commits { get; } = [];

    public Func<MachineRunCommit, MachineRunCommitResult?>? Script { get; set; }

    public Func<Guid, MachineRunDecision?>? DecideScript { get; set; }

    public Exception? AdmitFault { get; set; }

    public Func<MachineWorkflowBook?, MachineRunDecision, Task<MachineWorkflowBook?>>? BookScript { get; set; }

    public List<MachineWorkflowBook?> Books { get; } = [];

    public Func<MachineRunPromotion>? PromoteScript { get; set; }

    public List<string> Calls { get; } = [];

    public bool PlaceReleasing { get; set; } = true;

    public Func<MachineRunCommit, Task>? BeforeCommit { get; set; }

    public Func<MachineRunCommit, Exception?>? LostAnswer { get; set; }

    public KernelCrashSwitch? Crash { get; set; }

    private sealed class Stored(MachineRunRow row, byte[] image, string cursor)
    {
        public MachineRunRow Row { get; set; } = row;

        public byte[] Image { get; set; } = image;

        public string Cursor { get; set; } = cursor;

        public IReadOnlyList<string> Keys { get; set; } = [];

        public IReadOnlyList<MachineRunPin> Pins { get; set; } = [];
    }

    public MachineRunRow Row(Guid executionId) => runs[executionId].Row;

    public RunImage ImageOf(Guid executionId) => RunImageSerializer.Deserialize(runs[executionId].Image);

    public byte[] BytesOf(Guid executionId) => runs[executionId].Image;

    public void Overwrite(Guid executionId, byte[] image) => runs[executionId].Image = image;

    public void OverwriteCursor(Guid executionId, string cursor) => runs[executionId].Cursor = cursor;

    public void Replace(Guid executionId, Func<MachineRunRow, MachineRunRow> change) => runs[executionId].Row = change(runs[executionId].Row);

    public Task AdmitAsync(MachineRunAdmission admission, CancellationToken cancellationToken = default)
    {
        if (AdmitFault is { } fault)
            throw fault;
        var row = new MachineRunRow(
            admission.ExecutionId, admission.WorkflowId, MachineRunState.Admitted, null, null, 0, 0, ++order, admission.OwnerUserId, admission.AutomationId,
            admission.StartKind, admission.TraceMode, admission.RecordLogEntries, admission.AdmittedAt, null, null);
        runs.Add(admission.ExecutionId, new Stored(row, admission.Image, admission.HistoryCursorJson) { Pins = admission.PinnedVersions });
        journal?.Add("admit");
        return Task.CompletedTask;
    }

    public Task<MachineRunDecision> DecideAsync(
        Guid executionId, DateTimeOffset now, Func<MachineRunSnapshot, MachineRunHistory> opening, CancellationToken cancellationToken = default)
    {
        Calls.Add($"decide:{executionId}");
        if (DecideScript?.Invoke(executionId) is { } scripted)
            return Task.FromResult(scripted);
        if (!runs.TryGetValue(executionId, out var stored))
            return Task.FromResult<MachineRunDecision>(new MachineRunDecision.Missing());
        if (stored.Row.State != MachineRunState.Admitted)
            return Task.FromResult<MachineRunDecision>(new MachineRunDecision.AlreadyDecided(stored.Row));
        var history = opening(new MachineRunSnapshot(stored.Row, stored.Image, stored.Cursor));
        Batches.Add(history.Batch);
        stored.Cursor = history.CursorJson;
        stored.Row = stored.Row with { State = MachineRunState.Running, GrantedAt = now, Revision = stored.Row.Revision + 1 };
        journal?.Add("granted");
        return Task.FromResult<MachineRunDecision>(new MachineRunDecision.Granted(stored.Row, []));
    }

    public async Task<MachineRunDecision> StartAsync(
        MachineRunAdmission admission, DateTimeOffset now, Func<MachineRunSnapshot, MachineRunHistory> opening, MachineWorkflowBook? book, CancellationToken cancellationToken)
    {
        Books.Add(book);
        var decision = await ((IMachineRunStore)this).StartAsync(admission, now, opening, cancellationToken).ConfigureAwait(false);
        return BookScript is { } script ? decision with { Book = await script(book, decision).ConfigureAwait(false) } : decision;
    }

    public Task<MachineRunPromotion> PromoteAsync(
        Guid workflowId, DateTimeOffset now, Func<MachineRunSnapshot, MachineRunHistory> opening, CancellationToken cancellationToken = default) =>
        Task.FromResult(Record("promote") ?? PromoteScript?.Invoke() ?? new MachineRunPromotion([], []));

    private MachineRunPromotion? Record(string call)
    {
        Calls.Add(call);
        return null;
    }

    public async Task<MachineRunCommitResult> CommitAsync(MachineRunCommit commit, CancellationToken cancellationToken = default)
    {
        Crash?.Check();
        Commits.Add(commit);
        if (BeforeCommit is { } before)
            await before(commit).ConfigureAwait(false);
        var result = Commit(commit);
        return LostAnswer?.Invoke(commit) is { } lost ? throw lost : result;
    }

    private MachineRunCommitResult Commit(MachineRunCommit commit)
    {
        if (!runs.TryGetValue(commit.ExecutionId, out var stored))
            return new MachineRunCommitResult.Missing();
        if (stored.Row.Revision != commit.ExpectedRevision)
            return new MachineRunCommitResult.Conflict(stored.Row);
        if (Script?.Invoke(commit) is { } scripted)
            return scripted;
        var before = stored.Row;
        var released = PlaceReleasing && ReleasesThePlace(before, commit.Target);
        var next = commit.Target switch
        {
            MachineRunTarget.Running => before with { State = MachineRunState.Running, ParkedKind = null },
            MachineRunTarget.Parked parked => before with { State = MachineRunState.Parked, ParkedKind = parked.Kind },
            MachineRunTarget.Finished finished => before with { State = MachineRunState.Finished, ParkedKind = null, Outcome = finished.Outcome, FinishedAt = commit.Now },
            _ => throw new InvalidOperationException("Unknown target."),
        };
        Validate(before, commit.Target);
        if (before.State == MachineRunState.Running && commit.Target is MachineRunTarget.Parked)
            next = next with { WaitSequence = before.WaitSequence + 1 };
        next = next with { Revision = before.Revision + 1 };
        stored.Row = next;
        stored.Image = commit.Image;
        stored.Keys = commit.Target is MachineRunTarget.Parked p ? p.Keys : [];
        if (commit.History is { } history)
        {
            Batches.Add(history.Batch);
            stored.Cursor = history.CursorJson;
        }

        journal?.Add($"commit:{commit.Target.GetType().Name}");
        return new MachineRunCommitResult.Committed(next, released);
    }

    private static bool ReleasesThePlace(MachineRunRow before, MachineRunTarget target) => (before.State, target) switch
    {
        (MachineRunState.Running, MachineRunTarget.Finished) => true,
        (MachineRunState.Running, MachineRunTarget.Parked { Kind: not MachineRunParkedKind.Sleep }) => true,
        (MachineRunState.Parked, MachineRunTarget.Finished) when before.ParkedKind == MachineRunParkedKind.Sleep => true,
        _ => false,
    };

    private static void Validate(MachineRunRow before, MachineRunTarget target)
    {
        var allowed = (before.State, before.ParkedKind, target) switch
        {
            (MachineRunState.Running, _, _) => true,
            (MachineRunState.Parked, _, MachineRunTarget.Running or MachineRunTarget.Finished) => true,
            (MachineRunState.Parked, MachineRunParkedKind.Sleep, MachineRunTarget.Parked { Kind: MachineRunParkedKind.Sleep }) => true,
            (MachineRunState.Parked, MachineRunParkedKind kind, MachineRunTarget.Parked parked) => kind == parked.Kind,
            _ => false,
        };
        if (!allowed)
            throw new InvalidOperationException($"The store does not allow {before.State}/{before.ParkedKind} -> {target}.");
    }

    public Task<MachineRunCancellation> CancelPendingAsync(Guid executionId, DateTimeOffset now, CancellationToken cancellationToken = default)
    {
        if (!runs.TryGetValue(executionId, out var stored))
            return Task.FromResult<MachineRunCancellation>(new MachineRunCancellation.Missing());
        if (stored.Row.State is not (MachineRunState.Admitted or MachineRunState.Queued or MachineRunState.RestartPending))
            return Task.FromResult<MachineRunCancellation>(new MachineRunCancellation.NotPending(stored.Row));
        stored.Row = stored.Row with { State = MachineRunState.Finished, Outcome = MachineRunOutcome.Cancelled, FinishedAt = now, Revision = stored.Row.Revision + 1 };
        return Task.FromResult<MachineRunCancellation>(new MachineRunCancellation.Cancelled(stored.Row));
    }

    public Exception? FindFault { get; set; }

    public int Finds { get; private set; }

    public Task<MachineRunSnapshot?> FindAsync(Guid executionId, CancellationToken cancellationToken = default)
    {
        Finds++;
        return FindFault is { } fault
            ? throw fault
            : Task.FromResult(runs.TryGetValue(executionId, out var stored) ? new MachineRunSnapshot(stored.Row, stored.Image, stored.Cursor) : null);
    }

    public Task<IReadOnlyList<MachineRunRow>> ListUnfinishedAsync(Guid? workflowId, CancellationToken cancellationToken = default)
    {
        Calls.Add("list");
        return Task.FromResult<IReadOnlyList<MachineRunRow>>(
            [.. runs.Values.Select(stored => stored.Row).Where(row => row.State != MachineRunState.Finished && (workflowId is null || row.WorkflowId == workflowId)).OrderBy(row => row.AdmissionOrder)]);
    }

    public IReadOnlyList<MachineRunPin> PinsOf(Guid executionId) => runs[executionId].Pins;

    public Task<IReadOnlyList<MachineRunPinned>> FindPinnedAsync(
        IReadOnlyCollection<Guid>? versionIds, IReadOnlyCollection<Guid>? workflowIds, CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyList<MachineRunPinned>>(
            [.. runs.Values
                .Where(stored => stored.Row.State != MachineRunState.Finished)
                .SelectMany(stored => stored.Pins
                    .Where(pin => versionIds?.Contains(pin.VersionId) == true || workflowIds?.Contains(pin.WorkflowId) == true)
                    .Select(pin => new MachineRunPinned(stored.Row.ExecutionId, pin.WorkflowId, pin.VersionId)))]);

    public Task<IReadOnlyList<MachineRunWaiter>> FindWaitersAsync(IReadOnlyCollection<string> keys, CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyList<MachineRunWaiter>>(
            [.. runs.Values
                .Where(stored => stored.Row.State == MachineRunState.Parked && stored.Row.ParkedKind is MachineRunParkedKind.Trigger or MachineRunParkedKind.Recheck)
                .SelectMany(stored => stored.Keys.Where(keys.Contains).Select(key => new MachineRunWaiter(stored.Row.ExecutionId, stored.Row.WorkflowId, key, stored.Row.WaitSequence)))]);
}
