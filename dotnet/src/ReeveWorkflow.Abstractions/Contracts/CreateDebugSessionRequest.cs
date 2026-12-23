namespace ReeveWorkflow.Abstractions;

/// <summary>Optional body for a host's debug-session endpoint: the nodes to pause at.</summary>
public sealed record CreateDebugSessionRequest(
    IReadOnlyList<string>? BreakpointNodeIds = null
);
