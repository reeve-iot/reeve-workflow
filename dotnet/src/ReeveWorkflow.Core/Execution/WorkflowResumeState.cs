using ReeveWorkflow.Core.Compilation;
using ReeveWorkflow.Abstractions;
using ReeveWorkflow.Core.Hosting;
using ReeveWorkflow.Core.Model;

namespace ReeveWorkflow.Core.Execution;

internal sealed class WorkflowResumeState(WorkflowResumeEntry entry, IWorkflowRunScope scope)
{
    public WorkflowResumeEntry Entry { get; } = entry;

    public IWorkflowRunScope Scope { get; } = scope;

    public Workflow Workflow { get; set; } = null!;

    public WorkflowExecutionLog ExecutionLog { get; set; } = null!;

    public WorkflowVersion PinnedVersion { get; set; } = null!;

    public WorkflowSuspensionStatePayload Payload { get; set; } = null!;

    public Guid? StateExecutionId { get; set; }

    public string? InputNodeId { get; set; }

    public int CallDepth { get; set; }

    public IReadOnlyList<WorkflowContinuationFrame> Continuation { get; set; } = [];

    public string? ContinuationRoot { get; set; }

    public string ResumeVariablesJson { get; set; } = "{}";

    public WorkflowSubRunAnswer? SubRunAnswer { get; set; }

    public bool StartedARun { get; set; }

    public WorkflowDefinition Definition { get; set; } = null!;

    public WorkflowProgram Program { get; set; } = null!;

    public CompiledWalk RootWalk { get; set; } = null!;

    public Dictionary<string, IReadOnlyDictionary<string, object?>> ExecutedOutputs { get; set; } = [];

    public Guid? TriggerIdForRun { get; set; }

    public TriggerEnvelope? TriggerEnvelopeForRun { get; set; }

    public IReadOnlyDictionary<string, object?>? BlockOutputs { get; set; }

    public IReadOnlyDictionary<string, object?>? AuditOutputs { get; set; }

    public Exception? ResumedFailure { get; set; }

    public IReadOnlyDictionary<string, object?>? InputParameters { get; set; }

    public System.Diagnostics.Stopwatch ResumedFor { get; set; } = null!;
}
