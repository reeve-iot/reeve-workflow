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
[Experimental("RWMACHINE001")]
public sealed record MachineOneXAttempt(
    int Number, IReadOnlyList<WorkflowExecutionStep> Steps, IReadOnlyList<WorkflowExecutionLogEntry> Log, Exception? Failure, WorkflowRunEnding? Ending)
{
    /// <summary>The run's own timeout ended the attempt.</summary>
    public bool TimedOut => Ending?.Outcome == WorkflowAttemptOutcome.TimedOut;
}

/// <summary>A whole run on the 1.x executor: its attempts and, when the last one finished, the run's result outputs and the outputs of every node.</summary>
[Experimental("RWMACHINE001")]
public sealed record MachineOneXRun(
    IReadOnlyList<MachineOneXAttempt> Attempts, IReadOnlyDictionary<string, object?>? Outputs,
    IReadOnlyDictionary<string, IReadOnlyDictionary<string, object?>>? NodeOutputs = null)
{
    /// <summary>The last attempt.</summary>
    public MachineOneXAttempt Last => Attempts[^1];
}

/// <summary>Runs a world's workflow on the 1.x graph executor and its run-attempt rules, on the world's fake clock: when the executor waits for a timer, the clock moves to it.</summary>
[Experimental("RWMACHINE001")]
public static class MachineOneXRunner
{
    private const int MaxPumps = 10_000;

    /// <summary>Runs <paramref name="world"/>'s workflow to its end, retrying a failed attempt as the run's retry policy says.</summary>
    /// <param name="world">The world.</param>
    /// <param name="blocks">The registry to run on instead of the world's.</param>
    /// <exception cref="MachineDriverException">The executor waits with no timer to advance to (<see cref="MachineDriverRules.OneXStuck"/>).</exception>
    public static async Task<MachineOneXRun> RunAsync(MachineWorld world, IWorkflowBlocks? blocks = null)
    {
        ArgumentNullException.ThrowIfNull(world);
        var process = world.Boot();
        var start = world.Start;
        var executor = new WorkflowGraphExecutor(
            blocks ?? world.Blocks, NullLoggerFactory.Instance, NullWorkflowMetrics.Instance, NullWorkflowNodeObserver.Instance, world.Helpers, world.Options);
        var seed = process.Program.ParameterNode is { } parameterNode ? parameterNode.NodeId : null;
        var compiled = CompiledWalk.Root(world.Compiled.Program);
        var retry = start.RunRetryPolicy;
        var allowed = WorkflowRunAttempt.AttemptsAllowed(retry);
        var attempts = new List<MachineOneXAttempt>();
        var hangs = new HangCount();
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
            if (seed is not null)
                executed[seed] = start.Parameters;
            var walk = executor.ExecuteGraphAsync(
                executed, world.Compiled.WorkflowId, start.ExecutionId, start.UserId, process.Services, log, steps, WorkflowTraceMode.Full,
                debugMode: false, iterationIndex: null, callStackJson: null, depth: 0, visitedNodeIds: [], isInsideTryCatch: false,
                inputParametersForRun: start.Parameters, triggerIdForRun: start.TriggerId, triggerEnvelopeForRun: start.Envelope,
                cancellationToken: timeout?.Token ?? CancellationToken.None, compiled: compiled, parameterSignature: world.Compiled.Signature);
            try
            {
                var all = await PumpAsync(walk, world, hangs).ConfigureAwait(false);
                attempts.Add(new MachineOneXAttempt(number, steps, log, null, null));
                return new MachineOneXRun(attempts, WorkflowExecutionHelpers.BuildResultOutputs(all, compiled), all);
            }
            catch (MachineDriverException)
            {
                throw;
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

    private sealed class HangCount
    {
        public int Consumed { get; set; }
    }

    private static async Task<T> PumpAsync<T>(Task<T> task, MachineWorld world, HangCount hangs)
    {
        for (var pump = 0; pump < MaxPumps; pump++)
        {
            while (true)
            {
                if (task.IsCompleted)
                    return await task.ConfigureAwait(false);
                var changed = world.Tracking.Changed;
                var hangEntry = world.Ledger?.NextHangEntry ?? changed;
                if (world.Ledger is { } ledger && ledger.HangsEntered > hangs.Consumed)
                {
                    hangs.Consumed++;
                    break;
                }

                if (world.Tracking.HasLiveDelay)
                    break;
                await Task.WhenAny(task, changed, hangEntry).ConfigureAwait(false);
            }

            var now = world.Clock.GetUtcNow();
            if (world.Tracking.NextDue() is not { } due || due <= now)
                throw new MachineDriverException(
                    MachineDriverRules.OneXStuck,
                    $"The 1.x executor is waiting at {now:O} and has no timer to advance to; a block waits for something other than the clock.");
            world.Clock.SetUtcNow(due);
        }

        throw new MachineDriverException(MachineDriverRules.StepLimit, $"The 1.x executor did not end after {MaxPumps} clock advances.");
    }
}
