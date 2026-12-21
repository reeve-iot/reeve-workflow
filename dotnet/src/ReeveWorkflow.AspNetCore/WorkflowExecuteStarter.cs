using System.Diagnostics.CodeAnalysis;

namespace ReeveWorkflow.AspNetCore;

/// <summary>A host's own start path for the execute endpoint of <c>MapWorkflowApi</c>. The endpoint resolves it per
/// request from the request's services; when none is registered it runs the start on
/// <see cref="ReeveWorkflow.Abstractions.IWorkflowEngine"/>. Nothing else in the library resolves it.</summary>
/// <remarks>It is called only after the request body was read and the caller passed the catalog check
/// (<c>IWorkflowCatalog.GetWorkflowAsync</c> for that caller), so the library still answers 401, 400 and 404 itself.
/// The outputs are written as the engine's are, through the host's JSON options chained with the library's resolver,
/// so they must be values the engine returns or types the host's resolver knows.
/// Throw the exceptions <see cref="ReeveWorkflow.Abstractions.IWorkflowEngine.ExecuteAsync"/> throws for the same
/// outcomes and the endpoint answers them as it answers the engine's:
/// <c>WorkflowValidationException</c>, <c>WorkflowDoesNotCompileException</c> and <c>WorkflowStartFindingsException</c>
/// are 400; <c>WorkflowNotFoundException</c> is 404; <c>WorkflowScriptingPermissionException</c> is 403;
/// <c>WorkflowStartRefusedException</c> is 403 with its <c>Code</c> under the <c>code</c> extension, except one whose
/// <c>Code</c> is <c>WorkflowStartRefusalCodes.AdmissionFaulted</c>, which is 503 with <c>Retry-After</c> and no
/// <c>code</c>; <c>WorkflowCompilationUnansweredException</c> is 503 with <c>Retry-After</c>;
/// <c>WorkflowNodeExecutionException</c>, <c>SubCanvasRethrowException</c> and <c>WorkflowRunTimedOutException</c> are
/// 200 with empty outputs; <c>WorkflowConcurrencyException</c> is 409; <c>WorkflowSupersededException</c> and
/// <c>WorkflowRunCancelledException</c> are 499 while the caller is still there. Any other exception is not caught by
/// the endpoint and reaches the host's own exception handling, which is how a host answers refusals of its own, a 503
/// with its own code included.</remarks>
[Experimental("RWMACHINE001")]
public interface IWorkflowExecuteStarter
{
    /// <summary>Starts the run and returns its outputs.</summary>
    /// <param name="start">What the request asked for.</param>
    /// <param name="cancellationToken">The request's: it is cancelled when the caller goes away.</param>
    Task<IReadOnlyDictionary<string, object?>> ExecuteAsync(WorkflowExecuteStart start, CancellationToken cancellationToken);
}

/// <summary>One start the execute endpoint hands to <see cref="IWorkflowExecuteStarter"/>.</summary>
/// <param name="WorkflowId">The workflow to run.</param>
/// <param name="CallerUserId">The authenticated caller. Which user the run executes as is the host's decision.</param>
/// <param name="InputParameters">The request's <c>inputParameters</c>; null for none.</param>
/// <param name="RecordLogEntries">The request's <c>debugMode</c>, true when absent: what the engine path passes as
/// <see cref="ReeveWorkflow.Abstractions.WorkflowRunObservation.RecordLogEntries"/>.</param>
[Experimental("RWMACHINE001")]
public sealed record WorkflowExecuteStart(
    Guid WorkflowId,
    Guid CallerUserId,
    IReadOnlyDictionary<string, object?>? InputParameters,
    bool RecordLogEntries);
