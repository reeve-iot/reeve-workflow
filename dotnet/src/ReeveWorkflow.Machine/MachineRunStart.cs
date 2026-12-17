using System.Diagnostics.CodeAnalysis;
using ReeveWorkflow.Core.Execution;
using ReeveWorkflow.Core.Model;

namespace ReeveWorkflow.Machine;

/// <summary>What a caller gives <see cref="MachineCore.Start"/> besides the program: the run's identity, its inputs, and the timeout
/// and retry policy of the workflow it runs.</summary>
[Experimental("RWMACHINE001")]
public sealed record MachineRunStart(
    Guid ExecutionId, Guid UserId, IReadOnlyDictionary<string, object?> Parameters, Guid? TriggerId, TriggerEnvelope? Envelope,
    int? ExecutionTimeoutSeconds, WorkflowRetryPolicy? RunRetryPolicy);
