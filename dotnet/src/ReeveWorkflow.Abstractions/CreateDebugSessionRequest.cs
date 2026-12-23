namespace ReeveWorkflow.Abstractions;

/// <summary>Optional body for POST /api/workflows/{workflowId}/debug-sessions.</summary>
public sealed record CreateDebugSessionRequest(
    IReadOnlyList<string>? BreakpointNodeIds = null
);
