using Microsoft.Extensions.Logging;
using ReeveWorkflow.Core.Compilation;
using ReeveWorkflow.Core.Hosting;

namespace ReeveWorkflow.Core.Execution;

internal sealed record WorkflowResumeSeams(
    IWorkflowRunScopeFactory ScopeFactory,
    WorkflowGraphExecutor GraphExecutor,
    IWorkflowMetrics Metrics,
    ILogger Logger,
    WorkflowResumeOptions Options,
    WorkflowCompilationService Compiler,
    IWorkflowRunStateStore? StateStore,
    IWorkflowSuspensionStore? Suspensions,
    IWorkflowRunCoordinatorPool? Coordinators,
    WorkflowResumeFences Fences);
