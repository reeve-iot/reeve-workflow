using System.Collections.Concurrent;
using ReeveWorkflow.Core.Execution;
using ReeveWorkflow.Core.Hosting;
using ReeveWorkflow.Core.Model;

namespace ReeveWorkflow.Machine.Testing;

internal sealed class MachineOneXRunState(Func<DateTimeOffset> now) : IWorkflowRunStateStore
{
    private readonly System.Threading.Lock gate = new();

    public Dictionary<Guid, WorkflowRunStateRow> Rows { get; } = [];

    public Task<Guid> BeginAsync(WorkflowRunStateBegin request, CancellationToken cancellationToken)
    {
        var id = Guid.NewGuid();
        lock (gate)
        {
            Rows[id] = new WorkflowRunStateRow
            {
                ExecutionId = id, WorkflowId = request.WorkflowId, Status = WorkflowRunStateStatus.Running,
                VariablesJson = request.VariablesJson, OwnedByReplicaId = request.OwnedByReplicaId, ParentExecutionId = request.ParentExecutionId,
            };
        }

        return Task.FromResult(id);
    }

    public Task<WorkflowRunStateRow?> GetAsync(Guid executionId, CancellationToken cancellationToken)
    {
        lock (gate)
            return Task.FromResult(Rows.GetValueOrDefault(executionId));
    }

    public Task<bool> TransitionAsync(WorkflowRunStateTransition request, CancellationToken cancellationToken)
    {
        lock (gate)
        {
            if (!Rows.TryGetValue(request.ExecutionId, out var row) || row.Status != request.FromStatus
                || request.ExpectedOwnedByReplicaId is { } owner && row.OwnedByReplicaId != owner
                || request.ExpectedWaitForEventKey is { } key && row.WaitForEventKey != key
                || request.ExpectedVersion is { } version && row.Version != version)
                return Task.FromResult(false);
            Rows[request.ExecutionId] = row with
            {
                Status = request.ToStatus, CurrentBlockPath = request.CurrentBlockPath, VariablesJson = request.VariablesJson, WaitUntilUtc = request.WaitUntilUtc,
                WaitForEventKey = request.WaitForEventKey, OwnedByReplicaId = request.OwnedByReplicaId, Version = row.Version + 1,
                LastTransitionUtc = now(),
            };
            return Task.FromResult(true);
        }
    }

    public Task<bool> CompleteAsync(Guid executionId, WorkflowRunStateStatus terminalStatus, string? failureReason, CancellationToken cancellationToken)
    {
        lock (gate)
        {
            if (!Rows.TryGetValue(executionId, out var row) || row.Status is WorkflowRunStateStatus.Completed or WorkflowRunStateStatus.Failed or WorkflowRunStateStatus.Cancelled)
                return Task.FromResult(false);
            Rows[executionId] = row with { Status = terminalStatus };
            return Task.FromResult(true);
        }
    }
}

internal sealed class MachineOneXJournal
{
    private readonly System.Threading.Lock gate = new();
    private readonly List<WorkflowExecutionLog> opened = [];
    private readonly Dictionary<Guid, List<(IReadOnlyList<WorkflowExecutionLogEntry> Log, IReadOnlyList<WorkflowExecutionStep> Steps)>> details = [];

    public IReadOnlyList<WorkflowExecutionLog> Opened
    {
        get
        {
            lock (gate)
                return [.. opened];
        }
    }

    public IReadOnlyList<(IReadOnlyList<WorkflowExecutionLogEntry> Log, IReadOnlyList<WorkflowExecutionStep> Steps)> DetailsOf(Guid executionId)
    {
        lock (gate)
            return details.TryGetValue(executionId, out var found) ? [.. found] : [];
    }

    public IReadOnlyList<WorkflowExecutionLog> Admitted()
    {
        lock (gate)
            return [.. opened.Where(log => log.Status != WorkflowExecutionStatus.Failed || details.ContainsKey(log.Id))];
    }

    public IReadOnlyList<MachineOneXAttempt> Attempts()
    {
        lock (gate)
        {
            return [.. opened.Where(log => log.Status != WorkflowExecutionStatus.Failed || details.ContainsKey(log.Id)).Select((log, index) =>
            {
                var saves = details.GetValueOrDefault(log.Id) ?? [];
                return new MachineOneXAttempt(index + 1, [.. saves.SelectMany(save => save.Steps)], [.. saves.SelectMany(save => save.Log)], null, null);
            })];
        }
    }

    public Action<int>? AfterSavingDetails { get; set; }

    public IWorkflowRunJournal CreateScope() => new MachineOneXJournalScope(this);

    internal void Open(WorkflowExecutionLog log)
    {
        lock (gate)
        {
            opened.RemoveAll(existing => existing.Id == log.Id);
            opened.Add(Copy(log));
        }
    }

    internal void Save(
        IReadOnlyList<(WorkflowExecutionLog Log, object?[] Saved)> changes, bool saveDetails, Guid? executionId,
        IReadOnlyList<WorkflowExecutionLogEntry> logEntries, IReadOnlyList<WorkflowExecutionStep> executionSteps)
    {
        var saved = 0;
        lock (gate)
        {
            foreach (var (log, before) in changes)
            {
                var index = opened.FindIndex(existing => existing.Id == log.Id);
                if (index < 0)
                    opened.Add(Copy(log));
                else
                {
                    var merged = Copy(opened[index]);
                    Merge(merged, log, before);
                    opened[index] = merged;
                }
            }

            if (saveDetails && executionId is { } id)
            {
                if (!details.TryGetValue(id, out var list))
                    details[id] = list = [];
                list.Add(([.. logEntries], [.. executionSteps]));
                saved = list.Count;
            }
        }

        if (saved > 0)
            AfterSavingDetails?.Invoke(saved);
    }

    internal WorkflowExecutionLog? Load(Guid executionLogId)
    {
        lock (gate)
            return opened.FirstOrDefault(log => log.Id == executionLogId) is { } found ? Copy(found) : null;
    }

    private static readonly System.Reflection.PropertyInfo[] Fields =
        [.. new[]
        {
            nameof(WorkflowExecutionLog.Status), nameof(WorkflowExecutionLog.CompletedAtUtc), nameof(WorkflowExecutionLog.ErrorMessage),
            nameof(WorkflowExecutionLog.OutputsJson), nameof(WorkflowExecutionLog.ResultOutputsJson), nameof(WorkflowExecutionLog.FailureReason),
        }.Select(name =>
            typeof(WorkflowExecutionLog).GetProperty(name, System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic)!)];

    internal static object?[] Fingerprint(WorkflowExecutionLog log) => [.. Fields.Select(field => field.GetValue(log))];

    private static void Merge(WorkflowExecutionLog stored, WorkflowExecutionLog changed, object?[] before)
    {
        for (var index = 0; index < Fields.Length; index++)
        {
            var value = Fields[index].GetValue(changed);
            if (!Equals(value, before[index]))
                Fields[index].SetValue(stored, value);
        }
    }

    private static WorkflowExecutionLog Copy(WorkflowExecutionLog log)
    {
        var copy = new WorkflowExecutionLog(
            log.Id, log.AutomationId, log.WorkflowId, log.WorkflowVersionId, log.TriggerId, log.Status, log.StartedAtUtc, log.AttemptNumber);
        Merge(copy, log, new object?[Fields.Length]);
        return copy;
    }
}

internal sealed class MachineOneXJournalScope(MachineOneXJournal journal) : IWorkflowRunJournal
{
    private readonly System.Threading.Lock gate = new();
    private readonly Dictionary<Guid, (WorkflowExecutionLog Log, object?[] Saved)> tracked = [];

    public Task OpenRunAsync(WorkflowExecutionLog log, CancellationToken cancellationToken)
    {
        lock (gate)
        {
            journal.Open(log);
            tracked[log.Id] = (log, MachineOneXJournal.Fingerprint(log));
        }

        return Task.CompletedTask;
    }

    public Task<WorkflowExecutionLog?> LoadRunAsync(Guid executionLogId, CancellationToken cancellationToken)
    {
        lock (gate)
        {
            if (tracked.TryGetValue(executionLogId, out var known))
                return Task.FromResult<WorkflowExecutionLog?>(known.Log);
            var loaded = journal.Load(executionLogId);
            if (loaded is not null)
                tracked[executionLogId] = (loaded, MachineOneXJournal.Fingerprint(loaded));
            return Task.FromResult(loaded);
        }
    }

    public Task SaveRunAsync(CancellationToken cancellationToken)
    {
        Save(false, null, [], []);
        return Task.CompletedTask;
    }

    public Task SaveRunDetailsAsync(
        Guid? executionId, bool recordLogEntries, IReadOnlyList<WorkflowExecutionLogEntry> logEntries,
        IReadOnlyList<WorkflowExecutionStep> executionSteps, CancellationToken cancellationToken)
    {
        Save(true, executionId, logEntries, executionSteps);
        return Task.CompletedTask;
    }

    private void Save(bool saveDetails, Guid? executionId, IReadOnlyList<WorkflowExecutionLogEntry> logEntries, IReadOnlyList<WorkflowExecutionStep> executionSteps)
    {
        lock (gate)
        {
            var current = tracked
                .Select(entry => (entry.Key, entry.Value.Log, entry.Value.Saved, Now: MachineOneXJournal.Fingerprint(entry.Value.Log)))
                .Where(entry => !entry.Saved.SequenceEqual(entry.Now))
                .ToList();
            journal.Save([.. current.Select(entry => (entry.Log, entry.Saved))], saveDetails, executionId, logEntries, executionSteps);
            foreach (var entry in current)
                tracked[entry.Key] = (entry.Log, entry.Now);
        }
    }
}

internal sealed class MachineOneXSuspensions(MachineOneXJournal journal, Func<DateTimeOffset> now) : IWorkflowSuspensionStore, IWorkflowSuspensionResumeStore
{
    private readonly System.Threading.Lock gate = new();

    public sealed record Row(
        Guid Id, Guid ExecutionLogId, Guid WorkflowId, string BlockId, WorkflowSuspensionKind Kind, WorkflowSuspensionStatus Status, string ConfigJson,
        string StatePayloadJson, DateTimeOffset SuspendedAtUtc, DateTimeOffset TimeoutAtUtc, string? OutcomeJson, int TakeCount = 0);

    public List<Row> Rows { get; } = [];

    public List<ResumeContext> Resolved { get; } = [];

    public IReadOnlyList<Row> Snapshot()
    {
        lock (gate)
            return [.. Rows];
    }

    public Task<WorkflowSuspension> SuspendAsync(SuspendRequest request, CancellationToken cancellationToken)
    {
        var id = Guid.NewGuid();
        var at = now();
        lock (gate)
        {
            Rows.Add(new Row(id, request.ExecutionLogId, request.WorkflowId, request.BlockId, request.Kind, WorkflowSuspensionStatus.Suspended,
                request.ConfigJson, request.StatePayloadJson, at, request.TimeoutAtUtc, null));
        }

        return Task.FromResult(new WorkflowSuspension(id, request.ExecutionLogId, request.WorkflowId, request.BlockId, request.Kind, request.ConfigJson,
            request.StatePayloadJson, at, request.TimeoutAtUtc));
    }

    public Task CancelByExecutionAsync(Guid executionLogId, CancellationToken cancellationToken)
    {
        lock (gate)
        {
            for (var index = 0; index < Rows.Count; index++)
            {
                if (Rows[index].ExecutionLogId == executionLogId && Rows[index].Status == WorkflowSuspensionStatus.Suspended)
                    Rows[index] = Rows[index] with { Status = WorkflowSuspensionStatus.Cancelled };
            }
        }

        return Task.CompletedTask;
    }

    public void RegisterForResumption(WorkflowSuspension suspension)
    {
    }

    public void TearDownByExecution(Guid executionLogId)
    {
    }

    public Task<WorkflowSuspensionScan> ScanAsync(int afterPosition, int limit, CancellationToken cancellationToken) =>
        ScanAsync(WorkflowSuspensionScanCursor.Start, limit, null, cancellationToken);

    public Task<WorkflowSuspensionScan> ScanAsync(
        WorkflowSuspensionScanCursor after, int limit, IReadOnlyCollection<WorkflowSuspensionKind>? kinds, CancellationToken cancellationToken)
    {
        lock (gate)
        {
            var current = now();
            var mine = Rows.Where(row => row.Status == WorkflowSuspensionStatus.Suspended && (kinds is null || kinds.Contains(row.Kind)));
            var due = mine.Where(row => row.TimeoutAtUtc <= current)
                .Concat(mine.Where(row => row.TimeoutAtUtc > current && row.Kind is WorkflowSuspensionKind.WaitTemplate or WorkflowSuspensionKind.SubWorkflow))
                .Take(limit)
                .Select(row => new WorkflowSuspensionCandidate(
                    row.Id, row.ExecutionLogId, row.WorkflowId, row.BlockId, row.Kind, row.ConfigJson, row.StatePayloadJson, row.SuspendedAtUtc, row.TimeoutAtUtc))
                .ToList();
            return Task.FromResult(new WorkflowSuspensionScan(current, due, 0));
        }
    }

    public Task<WorkflowParkedRowRead?> GetParkedAsync(Guid? suspensionId, Guid? executionLogId, CancellationToken cancellationToken)
    {
        lock (gate)
        {
            var row = Rows.LastOrDefault(candidate => (suspensionId is null || candidate.Id == suspensionId) && (executionLogId is null || candidate.ExecutionLogId == executionLogId));
            if (row is null || row.Status != WorkflowSuspensionStatus.Suspended)
                return Task.FromResult<WorkflowParkedRowRead?>(new WorkflowParkedRowRead(now(), null) { NoLongerWaiting = row is not null });
            return Task.FromResult<WorkflowParkedRowRead?>(new WorkflowParkedRowRead(now(), new WorkflowSuspensionCandidate(
                row.Id, row.ExecutionLogId, row.WorkflowId, row.BlockId, row.Kind, row.ConfigJson, row.StatePayloadJson, row.SuspendedAtUtc, row.TimeoutAtUtc)));
        }
    }

    public Task<ResumeContext?> TryResolveAsync(
        Guid suspensionId, WorkflowSuspensionStatus status, string outcomeJson, DateTimeOffset resolvedAtUtc, CancellationToken cancellationToken)
    {
        lock (gate)
        {
            var index = Rows.FindIndex(row => row.Id == suspensionId && row.Status == WorkflowSuspensionStatus.Suspended);
            if (index < 0)
                return Task.FromResult<ResumeContext?>(null);
            var row = Rows[index] = Rows[index] with { Status = status, OutcomeJson = outcomeJson, TakeCount = Rows[index].TakeCount + 1 };
            var context = new ResumeContext
            {
                SuspensionId = row.Id, ExecutionLogId = row.ExecutionLogId, WorkflowId = row.WorkflowId, BlockId = row.BlockId, Kind = row.Kind,
                OutcomeJson = outcomeJson, StatePayloadJson = row.StatePayloadJson, SuspendedAtUtc = row.SuspendedAtUtc,
            };
            Resolved.Add(context);
            return Task.FromResult<ResumeContext?>(context);
        }
    }

    public Task<bool> ReleaseAsync(Guid suspensionId, WorkflowSuspensionStatus takenAs, CancellationToken cancellationToken)
    {
        lock (gate)
        {
            var index = Rows.FindIndex(row => row.Id == suspensionId && row.Status == takenAs);
            if (index < 0 || journal.Opened.FirstOrDefault(log => log.Id == Rows[index].ExecutionLogId)?.Status != WorkflowExecutionStatus.Running)
                return Task.FromResult(false);
            Rows[index] = Rows[index] with { Status = WorkflowSuspensionStatus.Suspended, OutcomeJson = null };
            return Task.FromResult(true);
        }
    }
}

internal sealed class CapturingLogger : Microsoft.Extensions.Logging.ILogger
{
    private readonly System.Threading.Lock gate = new();
    private readonly List<string> lines = [];

    public IReadOnlyList<string> Lines
    {
        get
        {
            lock (gate)
                return [.. lines];
        }
    }

    public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

    public bool IsEnabled(Microsoft.Extensions.Logging.LogLevel logLevel) => true;

    public void Log<TState>(
        Microsoft.Extensions.Logging.LogLevel logLevel, Microsoft.Extensions.Logging.EventId eventId, TState state, Exception? exception,
        Func<TState, Exception?, string> formatter)
    {
        lock (gate)
            lines.Add($"{logLevel}: {formatter(state, exception)}{(exception is null ? "" : " | " + exception.GetType().Name + ": " + exception.Message)}");
    }
}
