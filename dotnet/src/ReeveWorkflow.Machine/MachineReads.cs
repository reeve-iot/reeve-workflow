using ReeveWorkflow.Core.Compilation;
using ReeveWorkflow.Core.Expressions;

namespace ReeveWorkflow.Machine;

internal static class MachineReads
{
    private const string PreviousNamespace = "previous";

    public static IReadOnlyList<MachineValueKey> OfNode(CompiledNode node, IReadOnlySet<string> parameterNodes)
    {
        var reads = new SortedSet<MachineValueKey>();
        AddWires(reads, node, parameterNodes);
        foreach (var expression in node.Expressions.Values)
            AddPreviousReads(reads, expression.Tree, parameterNodes);
        return [.. reads];
    }

    public static IReadOnlyList<MachineValueKey> OfOutputs(IEnumerable<CompiledNode> outputNodes, IReadOnlySet<string> parameterNodes)
    {
        var reads = new SortedSet<MachineValueKey>();
        foreach (var node in outputNodes)
            AddWires(reads, node, parameterNodes);
        return [.. reads];
    }

    private static void AddWires(SortedSet<MachineValueKey> reads, CompiledNode node, IReadOnlySet<string> parameterNodes)
    {
        foreach (var edge in node.Incoming)
        {
            if (parameterNodes.Contains(edge.SourceNodeId))
                continue;
            foreach (var mapping in edge.Mappings)
            {
                if (!mapping.IsLiteral)
                    reads.Add(new MachineValueKey(MachineNodePath.Of(edge.SourceNodeId), mapping.SourceOutput));
            }
        }
    }

    private static void AddPreviousReads(SortedSet<MachineValueKey> reads, TypedExpression tree, IReadOnlySet<string> parameterNodes)
    {
        var pending = new Stack<TypedExpression>();
        pending.Push(tree);
        while (pending.TryPop(out var current))
        {
            switch (current)
            {
                case TypedRead { Namespace: PreviousNamespace } read when !parameterNodes.Contains(read.Key[0]):
                    reads.Add(new MachineValueKey(MachineNodePath.Of(read.Key[0]), read.Key[1]));
                    break;
                case TypedConversion conversion:
                    pending.Push(conversion.Operand);
                    break;
                case TypedOperation operation:
                    foreach (var operand in operation.Operands)
                        pending.Push(operand);
                    break;
                case TypedProjection projection:
                    pending.Push(projection.Subject);
                    break;
            }
        }
    }
}
