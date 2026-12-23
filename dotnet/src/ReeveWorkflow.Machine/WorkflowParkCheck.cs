using ReeveWorkflow.Abstractions;
using ReeveWorkflow.Core.Compilation;
using ReeveWorkflow.Core.Execution;
using ReeveWorkflow.Core.Model;

namespace ReeveWorkflow.Machine;

internal sealed class WorkflowSuspendConfigInvalidException(string nodeId, string reason)
    : Exception($"{WorkflowErrorCodes.SuspendConfigInvalid}: node '{nodeId}': {reason}."), IWorkflowCodedException
{
    public string Code => WorkflowErrorCodes.SuspendConfigInvalid;
}

internal static class WorkflowParkCheck
{
    private const string ConditionType = "Expression<Boolean>";

    public static CompiledExpression ConditionOf(CompiledNode node, string input)
    {
        var port = node.Shape.Inputs.FirstOrDefault(p => string.Equals(p.Name, input, StringComparison.Ordinal));
        if (port is null || !IsCondition(node, port))
            throw new WorkflowSuspendConfigInvalidException(node.NodeId, $"'{input}' is not an {ConditionType} input of the node");
        return node.Expressions.TryGetValue(input, out var expression) && expression.Tree is not null
            ? expression
            : throw new WorkflowSuspendConfigInvalidException(node.NodeId, $"input '{input}' holds no compiled expression");
    }

    private static bool IsCondition(CompiledNode node, PortShape port)
    {
        if (!port.Type.IsExpression
            || !PortTerm.TryParse(port.Type.Name, PortTermGrammar.Declaration, out var term, out _)
            || term is not { Kind: PortTermKind.Constructor, Name: "Expression", Arguments: [var argument] })
            return false;
        var result = argument.Kind == PortTermKind.Parameter
            ? node.TypeArguments.GetValueOrDefault(argument.Name)?.Term is { } bound
                ? argument.IsNullable ? bound.AsNullable() : bound
                : null
            : argument;
        return BooleanTerm.Equals(result);
    }

    private static readonly PortTerm BooleanTerm = PortTerm.Atom("Boolean");
}
