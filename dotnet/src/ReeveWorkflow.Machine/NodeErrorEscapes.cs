using ReeveWorkflow.Core.Execution;

namespace ReeveWorkflow.Machine;

internal static class NodeErrorEscapes
{
    internal static bool EscapesErrorPolicy(Exception exception) =>
        exception is SubCanvasRethrowException
            or InvalidWorkflowDefinitionException;
}
