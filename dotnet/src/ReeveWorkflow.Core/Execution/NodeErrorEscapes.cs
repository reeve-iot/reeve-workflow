namespace ReeveWorkflow.Core.Execution;

internal static class NodeErrorEscapes
{
    internal static bool EscapesErrorPolicy(Exception exception) =>
        exception is SubCanvasRethrowException
            or InvalidWorkflowDefinitionException;
}
