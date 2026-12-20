using System.Diagnostics.CodeAnalysis;
using ReeveWorkflow.Core.Execution;
using ReeveWorkflow.Core.Model;

namespace ReeveWorkflow.Machine;

/// <summary>What a caller gives <see cref="MachineCore.Start"/> besides the program: the run's identity, its inputs, and the timeout
/// and retry policy of the workflow it runs. <paramref name="StartChain"/> is the ids of the workflows whose starts led to this run, oldest
/// first, exactly as the host gives them; the machine neither reads nor checks it, and every leaf's context carries it as given.</summary>
[Experimental("RWMACHINE001")]
public sealed record MachineRunStart(
    Guid ExecutionId, Guid UserId, IReadOnlyDictionary<string, object?> Parameters, Guid? TriggerId, TriggerEnvelope? Envelope,
    IReadOnlyList<Guid> StartChain, int? ExecutionTimeoutSeconds, WorkflowRetryPolicy? RunRetryPolicy);
