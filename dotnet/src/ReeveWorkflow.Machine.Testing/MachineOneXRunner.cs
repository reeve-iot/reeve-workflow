using System.Diagnostics.CodeAnalysis;
using Microsoft.Extensions.Logging.Abstractions;
using System.Diagnostics;
using ReeveWorkflow.Core.Execution;
using ReeveWorkflow.Core.Hosting;
using ReeveWorkflow.Core.Hosting.Defaults;
using ReeveWorkflow.Core.Model;

namespace ReeveWorkflow.Machine.Testing;

internal sealed record MachineOneXAttempt(
    int Number, IReadOnlyList<WorkflowExecutionStep> Steps, IReadOnlyList<WorkflowExecutionLogEntry> Log, Exception? Failure, WorkflowRunEnding? Ending)
{
    public bool TimedOut => Ending?.Outcome == WorkflowAttemptOutcome.TimedOut;
}

internal sealed record MachineOneXRun(
    IReadOnlyList<MachineOneXAttempt> Attempts, IReadOnlyDictionary<string, object?>? Outputs,
    IReadOnlyDictionary<string, IReadOnlyDictionary<string, object?>>? NodeOutputs = null)
{
    public MachineOneXAttempt Last => Attempts[^1];
}

internal static class MachineOneXRunner
{
    public const double JitterRandomizer = 0.5;

    public static async Task<MachineOneXRun> RunAsync(MachineWorld world, IWorkflowBlocks? blocks = null)
    {
        ArgumentNullException.ThrowIfNull(world);
        var start = world.Start;
        var awaited = world.LeafMode == MachineLeafMode.Awaited;
        var registry = blocks ?? world.NewBlocks();
        if (awaited)
            MachineAwaited.RefuseSuspendingBlocks(registry, world.Compiled.Lower());
        var executor = new WorkflowGraphExecutor(
            registry, NullLoggerFactory.Instance, NullWorkflowMetrics.Instance, NullWorkflowNodeObserver.Instance, world.NewHelpers(),
            world.ExecutorOptions().WithRetryRandomizer(() => JitterRandomizer),
            sleepRunner: world.Options.DurableSleepBlockTypeIds.Count == 0 ? null : new WorkflowSleepRunner(
                new NoRunStates(), NullLogger.Instance, new WorkflowSleepOptions
                {
                    CancellationPollInterval = TimeSpan.FromDays(1),
                    TimeProvider = new DriftingClock(awaited ? world.Tracking.ExecutorView : world.Time),
                }));
        var compiled = CompiledWalk.Root(world.Compiled.Program);
        var services = world.NewServices();
        var retry = start.RunRetryPolicy;
        var allowed = WorkflowRunAttempt.AttemptsAllowed(retry);
        var attempts = new List<MachineOneXAttempt>();
        var what = $"The 1.x walk of workflow {world.Compiled.WorkflowId}";
        using var between = awaited ? world.Tracking.OpenRun() : null;
        for (var number = 1; ; number++)
        {
            if (number > 1)
            {
                var backoff = TimeSpan.FromMilliseconds(WorkflowRunAttempt.BackoffDelayMs(retry, number));
                if (between is not null)
                    await MachineAwaited.BeforeMovingTheClockAsync(world, between, what, world.Clock.GetUtcNow() + backoff).ConfigureAwait(false);
                world.Clock.Advance(backoff);
            }

            var steps = new List<WorkflowExecutionStep>();
            var log = new List<WorkflowExecutionLogEntry>();
            using var timeout = start.ExecutionTimeoutSeconds is > 0 and var seconds
                ? new CancellationTokenSource(TimeSpan.FromSeconds(seconds), awaited ? world.Tracking.ExecutorView : world.Time)
                : null;
            using var walkToken = CancellationTokenSource.CreateLinkedTokenSource(world.Cancellation, timeout?.Token ?? CancellationToken.None);
            var executed = new Dictionary<string, IReadOnlyDictionary<string, object?>>();
            if (compiled.InputNodeId is { } input)
                executed[input] = start.Parameters;
            Func<Task<Dictionary<string, IReadOnlyDictionary<string, object?>>>> startWalk = () => executor.ExecuteGraphAsync(
                executed, world.Compiled.WorkflowId, start.ExecutionId, start.UserId, services, log, steps, WorkflowTraceMode.Full,
                debugMode: false, iterationIndex: null, callStackJson: null, depth: 0, visitedNodeIds: [], isInsideTryCatch: false,
                inputParametersForRun: start.Parameters, triggerIdForRun: start.TriggerId, triggerEnvelopeForRun: start.Envelope,
                cancellationToken: walkToken.Token, compiled: compiled, parameterSignature: world.Compiled.Signature);
            var walk = awaited
                ? MachineAwaited.RunWalkAsync(world, startWalk, what)
                : MachinePump.Run(world, startWalk, MachineDriverRules.OneXStuck, what);
            try
            {
                var all = await walk.ConfigureAwait(false);
                var outputs = WorkflowExecutionHelpers.BuildResultOutputs(all, compiled);
                attempts.Add(new MachineOneXAttempt(number, steps, log, null, null));
                return await Ended(world, between, new MachineOneXRun(attempts, outputs, all)).ConfigureAwait(false);
            }
            catch (MachineDriverException)
            {
                throw;
            }
            catch (SuspendedWorkflowException suspended)
            {
                attempts.Add(new MachineOneXAttempt(number, steps, log, suspended, null));
                return await Ended(world, between, new MachineOneXRun(attempts, null)).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                var ending = WorkflowRunEnding.Decide(new WorkflowRunExit
                {
                    WorkflowId = world.Compiled.WorkflowId,
                    Thrown = ex,
                    TimeoutFired = timeout?.IsCancellationRequested == true,
                    CallerCancelled = world.Cancellation.IsCancellationRequested,
                    TimeoutSeconds = start.ExecutionTimeoutSeconds,
                    AttemptNumber = number,
                    MaxAttempts = allowed,
                });
                attempts.Add(new MachineOneXAttempt(number, steps, log, ex, ending));
                if (!ending.TryAgain)
                    return await Ended(world, between, new MachineOneXRun(attempts, null)).ConfigureAwait(false);
            }
        }
    }

    private static async Task<MachineOneXRun> Ended(MachineWorld world, AwaitedWindow? between, MachineOneXRun run)
    {
        if (between is not null)
            await MachineAwaited.RefuseTimersOutsideALeafAsync(world, between).ConfigureAwait(false);
        return run;
    }
}

internal sealed class NoRunStates : IWorkflowRunStateStore
{
    public Task<Guid> BeginAsync(WorkflowRunStateBegin request, CancellationToken cancellationToken) => throw new NotSupportedException();

    public Task<WorkflowRunStateRow?> GetAsync(Guid executionId, CancellationToken cancellationToken) => throw new NotSupportedException();

    public Task<bool> TransitionAsync(WorkflowRunStateTransition request, CancellationToken cancellationToken) => throw new NotSupportedException();

    public Task<bool> CompleteAsync(Guid executionId, WorkflowRunStateStatus terminalStatus, string? failureReason, CancellationToken cancellationToken) =>
        throw new NotSupportedException();
}

internal sealed class DriftingClock(TimeProvider inner) : TimeProvider
{
    public override DateTimeOffset GetUtcNow() => inner.GetUtcNow();

    public override TimeZoneInfo LocalTimeZone => inner.LocalTimeZone;

    public override long TimestampFrequency => inner.TimestampFrequency;

    public override long GetTimestamp() =>
        inner.GetTimestamp() + (long)(Stopwatch.GetTimestamp() * (double)inner.TimestampFrequency / Stopwatch.Frequency);

    public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period) => inner.CreateTimer(callback, state, dueTime, period);
}
