using System.Diagnostics;
using System.Text.Json;
using ReeveWorkflow.Core.Compilation;
using ReeveWorkflow.Core.Model;

namespace ReeveWorkflow.Core.Execution;

internal sealed class WorkflowNodeFailure
{
    private readonly WorkflowGraphWalk walk;
    private readonly WorkflowNodeRun run;
    private readonly Exception exception;
    private readonly DateTimeOffset endedAt;
    private readonly long durationMs;
    private readonly string errorMessage;

    public WorkflowNodeFailure(WorkflowGraphWalk walk, WorkflowNodeRun run, Exception exception)
    {
        this.walk = walk;
        this.run = run;
        this.exception = exception;
        endedAt = DateTimeOffset.UtcNow;
        durationMs = run.MillisecondsUntil(endedAt);
        errorMessage = WorkflowNodeFailureRules.CutMessage(exception.Message);
    }

    private CompiledNode Node => run.Node;

    private string DisplayName => run.Factory.DisplayName;

    public void NotifyFailed() => run.NotifyFailed(errorMessage, durationMs);

    public void Apply()
    {
        var policy = Node.ErrorPolicy;
        var code = WorkflowFailureCoding.Of(exception);
        var caughtBy = CaughtBy(policy.Policy);
        Mark(run.Activity, policy.Policy, caught: caughtBy is not null);
        walk.Executor.Metrics.RecordNodeError(
            Node.Shape.BlockTypeId, policy.Policy.ToString(), caughtBy is not null, exception.GetType().Name);

        var errorJson = ErrorJson(policy.Policy);
        var failure = new WorkflowStepFailure(errorMessage, StackTrace(), errorJson);
        switch (policy.Policy)
        {
            case NodeErrorPolicy.FailWorkflow:
                FailWorkflow(failure);
                break;
            case NodeErrorPolicy.ContinueWithDefault:
                ContinueWithDefault(policy, failure);
                break;
            case NodeErrorPolicy.EmitError:
                EmitError(code, failure);
                break;
            case NodeErrorPolicy.Skip:
                Skip(failure);
                break;
        }
    }

    private string? CaughtBy(NodeErrorPolicy policy)
    {
        return WorkflowNodeFailureRules.CaughtBy(policy, walk.Scope.IsInsideTryCatch);
    }

    private void Mark(Activity? activity, NodeErrorPolicy policy, bool caught)
    {
        activity?.SetStatus(ActivityStatusCode.Error, exception.Message);
        activity?.AddException(exception);
        activity?.SetTag("workflow.node.error_policy", policy.ToString());
        activity?.SetTag("workflow.node.error_caught", caught);
    }

    private string? StackTrace()
    {
        return WorkflowNodeFailureRules.CutStackTrace(exception.StackTrace);
    }

    private string ErrorJson(NodeErrorPolicy policy) =>
        JsonSerializer.Serialize(
            WorkflowNodeFailureRules.ErrorNote(
                exception.GetType().Name, errorMessage, Node.Shape.BlockTypeId, Node.NodeId, policy, walk.Scope.IsInsideTryCatch, endedAt),
            CoreJson.Info<WorkflowNodeErrorNote>());

    private void FailWorkflow(WorkflowStepFailure failure)
    {
        walk.Journal.Log(Node, LogEntryLevel.Error,
            WorkflowNodeFailureRules.FailWorkflowLog(DisplayName, errorMessage));
        NotifyFailed();
        walk.Journal.Step(run, endedAt, durationMs, WorkflowExecutionStepStatus.Failed, null, failure);

        throw new WorkflowNodeExecutionException(exception.Message, Node.NodeId, Node.Shape.BlockTypeId, exception);
    }

    private void ContinueWithDefault(NodeErrorConfig policy, WorkflowStepFailure failure)
    {
        walk.Journal.Log(Node, LogEntryLevel.Warning,
            WorkflowNodeFailureRules.ContinueWithDefaultLog(DisplayName, errorMessage));

        string? unparsed = null;
        var defaultOutputs = Node.BindDefaultOutputs() ?? WorkflowGraphExecutor.ReadDefaultOutputs(policy.DefaultOutputJson, out unparsed);
        defaultOutputs = GatedDefaults(defaultOutputs);
        if (unparsed is not null)
        {
            walk.Journal.Log(Node, LogEntryLevel.Warning,
                WorkflowNodeFailureRules.DefaultOutputUnparsedLog(unparsed));
        }

        Continue(defaultOutputs, failure.ErrorJson);
    }

    private void EmitError(WorkflowFailureCode code, WorkflowStepFailure failure)
    {
        walk.Journal.Log(Node, LogEntryLevel.Warning,
            WorkflowNodeFailureRules.EmitErrorLog(DisplayName, errorMessage));

        var errorObject = WorkflowNodeFailureRules.ErrorObject(
            errorMessage, Node.Shape.BlockTypeId, exception.GetType().Name, Node.NodeId, DateTimeOffset.UtcNow, code.Code, code.Category);

        Continue(new Dictionary<string, object?> { ["_error"] = errorObject }, failure.ErrorJson);
    }

    private void Skip(WorkflowStepFailure failure)
    {
        walk.Journal.Log(Node, LogEntryLevel.Warning,
            WorkflowNodeFailureRules.SkipLog(DisplayName, errorMessage));

        walk.Skips.SkipDownstreamOf(walk.Scope.Compiled, Node.NodeId);
        run.NotifyCompleted(new Dictionary<string, object?>(), durationMs);
        walk.Journal.Step(run, endedAt, durationMs, WorkflowExecutionStepStatus.Skipped, null, failure);
    }

    private void Continue(Dictionary<string, object?> outputs, string errorJson)
    {
        run.Keep(outputs);
        run.NotifyCompleted(outputs, durationMs);
        walk.Journal.Step(run, endedAt, durationMs, WorkflowExecutionStepStatus.Succeeded, outputs,
            new WorkflowStepFailure(null, null, errorJson));
    }

    private Dictionary<string, object?> GatedDefaults(Dictionary<string, object?> defaults)
    {
        try
        {
            return ValueGate.Outputs(Node, defaults);
        }
        catch (WorkflowOutputTypeMismatchException ex)
        {
            throw new WorkflowNodeExecutionException(ex.Message, Node.NodeId, Node.Shape.BlockTypeId, ex);
        }
    }
}
