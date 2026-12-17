using System.Diagnostics.CodeAnalysis;
using Microsoft.Extensions.Logging.Abstractions;
using ReeveWorkflow.Core.Execution;
using ReeveWorkflow.Core.Hosting.Defaults;
using ReeveWorkflow.Core.Model;

namespace ReeveWorkflow.Machine.Testing;

/// <summary>One attempt of a run on the 1.x executor.</summary>
/// <param name="Number">The attempt, from 1.</param>
/// <param name="Steps">The steps it recorded, in order.</param>
/// <param name="Log">The log entries it recorded, in order.</param>
/// <param name="Failure">What the walk threw, or null when it finished.</param>
/// <param name="Ending">How the run's own ending rules (<see cref="WorkflowRunEnding"/>) read the attempt, or null when it finished.</param>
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

/// <summary>Runs a world's workflow on the 1.x graph executor and its run-attempt rules, on the world's fake clock. The executor's retry jitter reads
/// the fixed value <see cref="JitterRandomizer"/>, so its delays are repeatable; the machine applies the un-jittered delay, and the two differ only in how long a retry waits.
/// Each walk runs on one thread under a <see cref="MachinePump"/>: when it has not completed, the clock moves to the next due timer of any kind and the queue is drained again;
/// with no timer due the run is refused with <see cref="MachineDriverRules.OneXStuck"/>, and a walk that completes work on another thread with <see cref="MachineDriverRules.LeftThePump"/>.
/// A run that a block suspends ends as suspended and is not attempted again, as 1.x parks it.</summary>
internal static class MachineOneXRunner
{
    public const double JitterRandomizer = 0.5;

    public static async Task<MachineOneXRun> RunAsync(MachineWorld world, IWorkflowBlocks? blocks = null)
    {
        ArgumentNullException.ThrowIfNull(world);
        var start = world.Start;
        var executor = new WorkflowGraphExecutor(
            blocks ?? world.NewBlocks(), NullLoggerFactory.Instance, NullWorkflowMetrics.Instance, NullWorkflowNodeObserver.Instance, world.NewHelpers(),
            world.Options.WithRetryRandomizer(() => JitterRandomizer));
        var compiled = CompiledWalk.Root(world.Compiled.Program);
        var services = world.NewServices();
        var retry = start.RunRetryPolicy;
        var allowed = WorkflowRunAttempt.AttemptsAllowed(retry);
        var attempts = new List<MachineOneXAttempt>();
        for (var number = 1; ; number++)
        {
            if (number > 1)
                world.Clock.Advance(TimeSpan.FromMilliseconds(WorkflowRunAttempt.BackoffDelayMs(retry, number)));
            var steps = new List<WorkflowExecutionStep>();
            var log = new List<WorkflowExecutionLogEntry>();
            using var timeout = start.ExecutionTimeoutSeconds is > 0 and var seconds
                ? new CancellationTokenSource(TimeSpan.FromSeconds(seconds), world.Time)
                : null;
            var executed = new Dictionary<string, IReadOnlyDictionary<string, object?>>();
            if (compiled.InputNodeId is { } input)
                executed[input] = start.Parameters;
            var walk = MachinePump.Run(world, () => executor.ExecuteGraphAsync(
                executed, world.Compiled.WorkflowId, start.ExecutionId, start.UserId, services, log, steps, WorkflowTraceMode.Full,
                debugMode: false, iterationIndex: null, callStackJson: null, depth: 0, visitedNodeIds: [], isInsideTryCatch: false,
                inputParametersForRun: start.Parameters, triggerIdForRun: start.TriggerId, triggerEnvelopeForRun: start.Envelope,
                cancellationToken: timeout?.Token ?? CancellationToken.None, compiled: compiled, parameterSignature: world.Compiled.Signature),
                MachineDriverRules.OneXStuck, $"The 1.x walk of workflow {world.Compiled.WorkflowId}");
            try
            {
                var all = await walk.ConfigureAwait(false);
                attempts.Add(new MachineOneXAttempt(number, steps, log, null, null));
                return new MachineOneXRun(attempts, WorkflowExecutionHelpers.BuildResultOutputs(all, compiled), all);
            }
            catch (MachineDriverException)
            {
                throw;
            }
            catch (SuspendedWorkflowException suspended)
            {
                attempts.Add(new MachineOneXAttempt(number, steps, log, suspended, null));
                return new MachineOneXRun(attempts, null);
            }
            catch (Exception ex)
            {
                var ending = WorkflowRunEnding.Decide(new WorkflowRunExit
                {
                    WorkflowId = world.Compiled.WorkflowId,
                    Thrown = ex,
                    TimeoutFired = timeout?.IsCancellationRequested == true,
                    TimeoutSeconds = start.ExecutionTimeoutSeconds,
                    AttemptNumber = number,
                    MaxAttempts = allowed,
                });
                attempts.Add(new MachineOneXAttempt(number, steps, log, ex, ending));
                if (!ending.TryAgain)
                    return new MachineOneXRun(attempts, null);
            }
        }
    }
}
