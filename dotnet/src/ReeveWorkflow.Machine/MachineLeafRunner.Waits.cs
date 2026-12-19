using System.Diagnostics.CodeAnalysis;
using System.Text.Json;
using System.Text.Json.Nodes;
using ReeveWorkflow.Abstractions;
using ReeveWorkflow.Core.Compilation;
using ReeveWorkflow.Core.Execution;
using ReeveWorkflow.Core.Expressions;
using ReeveWorkflow.Core.Model;

namespace ReeveWorkflow.Machine;

/// <summary>A delivery a driver hands to a waiting leaf: the trigger or dependency key it names, the data it carries and, for a predicate wait, the scope variables.</summary>
[Experimental("RWMACHINE001")]
public sealed record MachineWakeDelivery(
    string Key, IReadOnlyDictionary<string, object?>? Data = null, IReadOnlyDictionary<string, object?>? Variables = null);

public sealed partial class MachineLeafRunner
{
    private LeafWaits SleepAnswer(
        MachineProgram program, CompiledNode node, InvokeLeaf invoke, IReadOnlyDictionary<string, object?> bound, IReadOnlyDictionary<string, object?>? observed)
    {
        var durationMs = WorkflowExecutionHelpers.SleepDurationOrThrow(bound);
        var time = WorkflowExecutionHelpers.SleepEnd(host.Clock.GetUtcNow(), durationMs);
        IReadOnlyDictionary<string, object?> outputs = new Dictionary<string, object?> { ["Completed"] = true, ["DurationMs"] = durationMs };
        var gated = ValueGate.Outputs(node, WorkflowNodeRun.WithPassthrough(node, bound, outputs));
        WorkflowOutputSize.EnsureWithin(node.NodeId, gated, options.MaxNodeOutputBytes);
        var canonical = RunImageValues.Canonicalize(program, invoke.Node, gated);
        return new LeafWaits(new RunImageWaitSleep(time, durationMs, RunImageWaitRules.CanonicalObject(canonical.Json)), observed);
    }

    private static RunImageWaitSpec SpecOf(CompiledNode node, IWorkflowBlockPlugin plugin, WorkflowWait wait)
    {
        RunImageWaitSpec spec;
        switch (wait)
        {
            case WorkflowWaitTrigger trigger:
                if (trigger.Check is { } predicate)
                {
                    WorkflowParkCheck.ConditionOf(node, predicate.Input);
                    if (plugin is not IWorkflowResumedOutputs)
                        throw new WorkflowSuspendConfigInvalidException(node.NodeId, $"block '{node.Shape.BlockTypeId}' parks a predicate wait and does not implement {nameof(IWorkflowResumedOutputs)}");
                }

                spec = new RunImageWaitTrigger(SortedKeys(trigger.Keys), trigger.Check is { } check ? new RunImageWaitCheck(check.Input) : null, trigger.Timeout, HostOf(trigger.HostJson));
                break;
            case WorkflowWaitUntil until:
                spec = new RunImageWaitUntil(until.Time, until.DurationMs, HostOf(until.HostJson));
                break;
            case WorkflowWaitRecheck recheck:
                WorkflowParkCheck.ConditionOf(node, recheck.Check.Input);
                spec = new RunImageWaitRecheck(recheck.Interval, new RunImageWaitCheck(recheck.Check.Input), SortedKeys(recheck.Keys ?? []), recheck.Timeout, HostOf(recheck.HostJson));
                break;
            default:
                throw new WorkflowSuspendConfigInvalidException(node.NodeId, "the block asked for a wait of a kind the machine does not know");
        }

        if (RunImageWaitRules.Check(spec) is { } problem)
            throw new WorkflowSuspendConfigInvalidException(node.NodeId, problem);
        return spec;
    }

    private static string? HostOf(string? hostJson)
    {
        if (hostJson is null)
            return null;
        try
        {
            return RunImageWaitRules.Canonical(hostJson);
        }
        catch (JsonException)
        {
            return hostJson;
        }
    }

    private static List<string> SortedKeys(IEnumerable<string> keys) => [.. keys.Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal)];

    /// <summary>Answers the input to apply for a wait that is due.</summary>
    /// <exception cref="MachineStepException">The run is not waiting, waits on a durable sleep (which the core completes itself), the block is no longer what the wait says, or <paramref name="due"/> is <see cref="MachineDue.TimedOut"/> for a wait that has no timeout or whose timeout has not come.</exception>
    public Task<MachineInput?> ResumeAsync(
        MachineProgram program, RunImage image, MachineDue due, IServiceProvider services, CancellationToken cancellationToken) =>
        ResumeCoreAsync(program, image, due, null, services, cancellationToken);

    /// <summary>Answers the input to apply for a delivery to a waiting leaf, or null when the wait stays as it is.</summary>
    /// <exception cref="MachineStepException">The run is not waiting, waits on a durable sleep, the delivery names a key the wait does not wait for, or the block is no longer what the wait says.</exception>
    public Task<MachineInput?> DeliverAsync(
        MachineProgram program, RunImage image, MachineWakeDelivery delivery, IServiceProvider services, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(delivery);
        return ResumeCoreAsync(program, image, null, delivery, services, cancellationToken);
    }

    private async Task<MachineInput?> ResumeCoreAsync(
        MachineProgram program, RunImage image, MachineDue? due, MachineWakeDelivery? delivery, IServiceProvider services, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(program);
        ArgumentNullException.ThrowIfNull(image);
        ArgumentNullException.ThrowIfNull(services);
        cancellationToken.ThrowIfCancellationRequested();
        if (image.Pending is not RunImageWaiting waiting || waiting.Spec is RunImageWaitSleep)
            throw new MachineStepException(MachineRules.InputNotExpected, "The run image does not wait at a leaf that a runner answers for. Ask Decide what to do.");
        var nodePath = waiting.Node.ToMachine();
        var leaf = program.LeafOf(nodePath) ?? throw new MachineStepException(MachineRules.ImagePendingMismatch, $"The run image says it waits at '{nodePath}', which is not a leaf of the program.");
        var policy = PolicyFor(program);
        var started = host.Clock.GetUtcNow();
        if (due == MachineDue.TimedOut)
        {
            if (RunImageWaitRules.TimeoutOf(waiting.Spec) is not { } runsOutAfter)
                throw new MachineStepException(MachineRules.InputNotExpected, $"The wait at '{nodePath}' has no timeout, so it cannot have run out. Ask Decide what is due.");
            if (started < waiting.Since + runsOutAfter)
                throw new MachineStepException(MachineRules.WaitNotDue, $"The wait at '{nodePath}' has until {waiting.Since + runsOutAfter:O}, and it is {started:O}. Ask Decide when.");
        }

        if (delivery is not null)
        {
            var keys = waiting.Spec switch
            {
                RunImageWaitTrigger trigger => trigger.Keys,
                RunImageWaitRecheck recheck => recheck.Keys,
                _ => [],
            };
            if (!keys.Contains(delivery.Key, StringComparer.Ordinal))
                throw new MachineStepException(MachineRules.WakeKeyUnknown, $"The delivery names '{delivery.Key}', which the wait at '{nodePath}' does not wait for.");
        }

        MachineLeafScope scope;
        try
        {
            scope = await MachineLeafScope.CreateAsync(program, image, nodePath, host, services, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (Ordinary(ex, cancellationToken))
        {
            if (ex is MachineLeafContextException { Code: MachineLeafContextRules.BlockNotRegistered })
                throw new MachineStepException(MachineRules.WaitBlockChanged, $"The run waits at '{nodePath}', and no block is registered under '{leaf.BlockTypeId}' any more.", ex);
            return LookupFailed(waiting, delivery, due, nodePath, ex);
        }

        var plugin = scope.Factory.Create();
        if (plugin is not IWorkflowLeafWaits)
            throw new MachineStepException(MachineRules.WaitBlockChanged,
                $"The run waits at '{nodePath}', and block '{leaf.BlockTypeId}' no longer implements IWorkflowLeafWaits.");
        if (waiting.Spec is RunImageWaitTrigger { Check: not null } && plugin is not IWorkflowResumedOutputs)
            throw new MachineStepException(MachineRules.WaitBlockChanged,
                $"The run waits at '{nodePath}' on a predicate, and block '{leaf.BlockTypeId}' no longer implements IWorkflowResumedOutputs.");

        TimeSpan? limit = null;
        if (MachineWaitDeadlines.Earliest(program, policy, image, started) is { } earliest)
            limit = earliest - started;
        using var timeout = limit is { } remaining ? new CancellationTokenSource(remaining < TimeSpan.Zero ? TimeSpan.Zero : remaining, host.Clock) : null;
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeout?.Token ?? CancellationToken.None);
        try
        {
            if (limit is { } left && left <= TimeSpan.Zero)
                return new WakeRanOut(started);
            var answer = await WakeAsync(program, image, waiting, scope, plugin, due, delivery, linked.Token).ConfigureAwait(false);
            return due == MachineDue.TimedOut && answer is LeafFailed failed ? failed with { AnswersTimeout = true } : answer;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException) when (timeout?.IsCancellationRequested == true)
        {
            return new WakeRanOut(started);
        }
    }

    private static MachineInput? LookupFailed(RunImageWaiting waiting, MachineWakeDelivery? delivery, MachineDue? due, MachineNodePath node, Exception ex)
    {
        var checks = waiting.Spec is RunImageWaitRecheck || waiting.Spec is RunImageWaitTrigger { Check: not null };
        if (checks && delivery is not null)
            return null;
        if (due == MachineDue.RecheckDue && waiting.Spec is RunImageWaitRecheck)
            return new WaitRechecked();
        throw new MachineStepException(MachineRules.WakeLookupFailed, $"A host lookup failed while the wake of the wait at '{node}' was prepared: {ex.Message}", ex);
    }

    private static bool Ordinary(Exception ex, CancellationToken cancellationToken) =>
        ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested;

    private async Task<MachineInput?> WakeAsync(
        MachineProgram program, RunImage image, RunImageWaiting waiting, MachineLeafScope scope, IWorkflowBlockPlugin plugin, MachineDue? due,
        MachineWakeDelivery? delivery, CancellationToken cancellationToken)
    {
        var node = scope.Node;
        string outcome;
        MachineWakeCause cause;
        WorkflowSuspensionKind kind;
        var nodePath = waiting.Node.ToMachine();
        switch (waiting.Spec)
        {
            case var _ when due == MachineDue.TimedOut:
                outcome = WorkflowWaitOutcomeJson.Build(WorkflowWaitOutcomes.TimedOut, null, null, null, null);
                cause = MachineWakeCause.Timeout;
                kind = KindOf(waiting.Spec);
                break;
            case RunImageWaitUntil until when due == MachineDue.UntilReached:
                outcome = WorkflowDurableSleep.OutcomeJson(
                    JsonSerializer.Serialize(new WorkflowSleepConfig(until.DurationMs, until.Time), CoreJson.Info<WorkflowSleepConfig>()), waiting.Since, until.Time);
                cause = MachineWakeCause.Until;
                kind = WorkflowSuspensionKind.Sleep;
                break;
            case RunImageWaitTrigger { Check: null } when delivery is not null:
                outcome = WorkflowWaitOutcomeJson.Build(WorkflowWaitOutcomes.Satisfied, WorkflowResumeDecisions.TriggerReason, delivery.Data, null, null);
                cause = MachineWakeCause.Trigger;
                kind = WorkflowSuspensionKind.WaitForTrigger;
                break;
            case RunImageWaitTrigger { Check: { } predicate } when delivery is not null:
            {
                var answer = await CheckAsync(scope, waiting, predicate.Input, delivery.Variables ?? new Dictionary<string, object?>(), cancellationToken).ConfigureAwait(false);
                if (answer.Result is not { } result)
                    return answer.Failed;
                if (!result.Satisfied)
                    return null;
                outcome = WorkflowWaitOutcomeJson.Build(WorkflowWaitOutcomes.Satisfied, WorkflowResumeDecisions.PollReason, null, null, result.Written);
                cause = MachineWakeCause.Poll;
                kind = WorkflowSuspensionKind.Predicate;
                break;
            }

            case RunImageWaitRecheck recheck:
            {
                var answer = await CheckAsync(scope, waiting, recheck.Check.Input, new Dictionary<string, object?>(), cancellationToken).ConfigureAwait(false);
                if (answer.Result is not { } result)
                    return answer.Failed ?? (due == MachineDue.RecheckDue ? new WaitRechecked() : null);
                if (!result.Satisfied)
                    return due == MachineDue.RecheckDue ? new WaitRechecked() : null;
                var byKey = delivery is not null;
                outcome = WorkflowWaitOutcomeJson.Build(
                    WorkflowWaitOutcomes.Satisfied, byKey ? WorkflowResumeDecisions.HelperChangeReason : WorkflowResumeDecisions.PollReason, null, true, null);
                cause = byKey ? MachineWakeCause.HelperChange : MachineWakeCause.Poll;
                kind = WorkflowSuspensionKind.WaitTemplate;
                break;
            }

            default:
                throw new MachineStepException(MachineRules.InputNotExpected, $"The wait at '{nodePath}' is not woken by what was asked.");
        }

        RunImageCanonicalValues canonical;
        try
        {
            var outputs = await OutputsOfAsync(scope, node, plugin, outcome, kind, cancellationToken).ConfigureAwait(false);
            var gated = ValueGate.Outputs(node, outputs);
            canonical = RunImageValues.Canonicalize(program, nodePath, gated);
        }
        catch (PersistedValueReadException ex)
        {
            return new LeafFailed(new MachineLeafError(
                WorkflowAbandonmentReasons.ResumeValueInvalid, null, $"{WorkflowAbandonmentReasons.ResumeValueInvalid}: outcome, node '{nodePath.NodeId}': {ex.Message}",
                ex.GetType().Name, null, false, true, false));
        }
        catch (WorkflowResumedFaultException ex)
        {
            return new LeafFailed(FaultOf(ex.Code, ex.Category, ex.Message));
        }
        catch (Exception ex) when (Ordinary(ex, cancellationToken))
        {
            return new LeafFailed(ErrorOf(ex, retryable: false));
        }

        return cause == MachineWakeCause.Timeout ? new WaitTimedOut(canonical) : new Woken(canonical, cause);
    }

    private static WorkflowSuspensionKind KindOf(RunImageWaitSpec spec) => spec switch
    {
        RunImageWaitTrigger { Check: not null } => WorkflowSuspensionKind.Predicate,
        RunImageWaitTrigger => WorkflowSuspensionKind.WaitForTrigger,
        RunImageWaitRecheck => WorkflowSuspensionKind.WaitTemplate,
        _ => WorkflowSuspensionKind.Sleep,
    };

    private static MachineLeafError FaultOf(string code, string? category, string message) =>
        new(code, category, message, nameof(WorkflowResumedFaultException), null, false, false, true);

    private async Task<IReadOnlyDictionary<string, object?>> OutputsOfAsync(
        MachineLeafScope scope, CompiledNode node, IWorkflowBlockPlugin plugin, string outcome, WorkflowSuspensionKind kind, CancellationToken cancellationToken)
    {
        if (plugin is not IWorkflowResumedOutputs mapping)
        {
            if (kind == WorkflowSuspensionKind.Sleep)
                return WorkflowDurableSleep.ResumedOutputs(outcome);
            var outputs = new Dictionary<string, object?>();
            WorkflowExecutionHelpers.FillResumeOutputs(outputs, outcome, kind);
            return outputs;
        }

        IReadOnlyDictionary<HelperPath, object?> helperValues = new Dictionary<HelperPath, object?>();
        try
        {
            if (node.HelperPaths.Count > 0)
                helperValues = await host.HelperResolver.ReadAsync(node.HelperPaths, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            throw new WorkflowResumedFaultException(WorkflowErrorCodes.ExpressionRuntimeError, null,
                $"Reading helper values for resumed node '{node.NodeId}' failed: {ex.Message}");
        }

        var context = WorkflowBlockContexts.Create(
            scope.Image.ExecutionId, scope.Leaf.Canvas.Callee?.OwnerId ?? scope.Image.UserId, scope.Host.BlockLogger, scope.Services, scope.Sandbox,
            subCanvasExecutor: null, node, scope.Expressions.For(node, helperValues, scope.Previous), secrets: null);
        return WorkflowGraphExecutor.MapResumedOutputs(mapping, outcome, context, node.Shape.BlockTypeId);
    }

    private sealed record CheckResult(bool Satisfied, Dictionary<string, object?>? Written);

    private sealed record CheckAnswer(CheckResult? Result, MachineInput? Failed);

    private async Task<CheckAnswer> CheckAsync(
        MachineLeafScope scope, RunImageWaiting waiting, string input, IReadOnlyDictionary<string, object?> variables, CancellationToken cancellationToken)
    {
        var node = scope.Node;
        var condition = WorkflowParkCheck.ConditionOf(node, input);
        var predicate = waiting.Spec is RunImageWaitTrigger;
        Dictionary<string, object?> admitted = [];
        Dictionary<string, object?>? written = null;
        if (predicate)
        {
            var port = node.Shape.Inputs.First(p => string.Equals(p.Name, input, StringComparison.Ordinal));
            if (BlockExpressions.Admitted(node, port, variables, out admitted) is not null)
                return new CheckAnswer(null, null);
            try
            {
                written = PersistedValueCodec.WriteVariables(admitted, node.ScopeVariables.GetValueOrDefault(input) ?? new Dictionary<string, ClosedPortType>())
                    .ToDictionary(pair => pair.Key, pair => (object?)pair.Value);
            }
            catch (Exception ex) when (Ordinary(ex, cancellationToken))
            {
                return new CheckAnswer(null, null);
            }
        }

        IReadOnlyDictionary<HelperPath, object?> helperValues = new Dictionary<HelperPath, object?>();
        try
        {
            if (condition.Tree.HelperPaths.Count > 0)
                helperValues = await host.HelperResolver.ReadAsync(condition.Tree.HelperPaths, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return new CheckAnswer(null, null);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return new CheckAnswer(null, new LeafFailed(FaultOf(
                WorkflowErrorCodes.ExpressionRuntimeError, null, $"Reading helper values for the parked candidate failed: {ex.GetType().Name}: {ex.Message}")));
        }

        object? answer;
        try
        {
            answer = scope.Expressions.For(node, helperValues, scope.Previous).Evaluate(input, admitted);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return new CheckAnswer(null, null);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            var code = WorkflowFailureCoding.Of(ex);
            return new CheckAnswer(null, new LeafFailed(FaultOf(WorkflowErrorCodes.ExpressionRuntimeError, code.Category, ex.Message)));
        }

        return (bool)answer! ? new CheckAnswer(new CheckResult(true, written), null) : new CheckAnswer(new CheckResult(false, null), null);
    }
}
