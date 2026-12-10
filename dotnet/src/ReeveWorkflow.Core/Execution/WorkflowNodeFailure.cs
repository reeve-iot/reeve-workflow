using System.Diagnostics;
using System.Text.Json;
using ReeveWorkflow.Core.Compilation;
using ReeveWorkflow.Core.Model;

namespace ReeveWorkflow.Core.Execution;

internal sealed class WorkflowNodeFailure
{
    private const int ErrorMessageLimit = 2000;

    private const int StackTraceLimit = 8000;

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
        errorMessage = exception.Message.Length > ErrorMessageLimit ? exception.Message[..ErrorMessageLimit] : exception.Message;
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

        var errorJson = ErrorJson(caughtBy, policy.Policy);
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
        if (policy != NodeErrorPolicy.FailWorkflow)
            return "errorPolicy";
        return walk.Scope.IsInsideTryCatch ? "TryCatch" : null;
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
        var stackTrace = exception.StackTrace;
        return stackTrace is { Length: > StackTraceLimit } ? stackTrace[..StackTraceLimit] : stackTrace;
    }

    private string ErrorJson(string? caughtBy, NodeErrorPolicy policy) =>
        JsonSerializer.Serialize(
            new WorkflowNodeErrorNote(exception.GetType().Name, errorMessage, Node.Shape.BlockTypeId, Node.NodeId, caughtBy,
                policy.ToString(), endedAt),
            CoreJson.Info<WorkflowNodeErrorNote>());

    private void FailWorkflow(WorkflowStepFailure failure)
    {
        walk.Journal.Log(Node, LogEntryLevel.Error,
            $"Block '{DisplayName}' failed with error (FailWorkflow policy): {errorMessage}");
        NotifyFailed();
        walk.Journal.Step(run, endedAt, durationMs, WorkflowExecutionStepStatus.Failed, null, failure);

        throw new WorkflowNodeExecutionException(exception.Message, Node.NodeId, Node.Shape.BlockTypeId, exception);
    }

    private void ContinueWithDefault(NodeErrorConfig policy, WorkflowStepFailure failure)
    {
        walk.Journal.Log(Node, LogEntryLevel.Warning,
            $"Block '{DisplayName}' failed with error (ContinueWithDefault policy): {errorMessage}. Using default output.");

        string? unparsed = null;
        var defaultOutputs = Node.BindDefaultOutputs() ?? WorkflowGraphExecutor.ReadDefaultOutputs(policy.DefaultOutputJson, out unparsed);
        defaultOutputs = GatedDefaults(defaultOutputs);
        if (unparsed is not null)
        {
            walk.Journal.Log(Node, LogEntryLevel.Warning,
                $"Failed to parse DefaultOutputJson: {unparsed}. Using empty outputs.");
        }

        Continue(defaultOutputs, failure.ErrorJson);
    }

    private void EmitError(WorkflowFailureCode code, WorkflowStepFailure failure)
    {
        walk.Journal.Log(Node, LogEntryLevel.Warning,
            $"Block '{DisplayName}' failed with error (EmitError policy): {errorMessage}. Emitting error output.");

        var errorObject = new Dictionary<string, object?>
        {
            ["message"] = errorMessage,
            ["blockTypeId"] = Node.Shape.BlockTypeId,
            ["exceptionType"] = exception.GetType().Name,
            ["nodeId"] = Node.NodeId,
            ["timestampUtc"] = DateTimeOffset.UtcNow,
            ["code"] = code.Code
        };
        if (code.Category is { } category)
            errorObject["category"] = category;

        Continue(new Dictionary<string, object?> { ["_error"] = errorObject }, failure.ErrorJson);
    }

    private void Skip(WorkflowStepFailure failure)
    {
        walk.Journal.Log(Node, LogEntryLevel.Warning,
            $"Block '{DisplayName}' failed with error (Skip policy): {errorMessage}. Skipping node and downstream nodes.");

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
