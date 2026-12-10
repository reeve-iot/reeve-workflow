using ReeveWorkflow.Abstractions;
using ReeveWorkflow.Core.Model;

namespace ReeveWorkflow.Core.Compilation;

internal sealed class BindingInputDeclarations(BindingTerms terms)
{
    public List<InputDecl> Of(CanvasFrame frame, WorkflowNodeDefinition node, BlockShape shape, FrameTypes frameTypes)
    {
        var decls = new List<InputDecl>();
        var claimed = new HashSet<string>(StringComparer.Ordinal);
        if (node.BlockTypeId == WorkflowGraphHelpers.WorkflowOutputBlockTypeId)
        {
            Claim(decls, claimed, frameTypes.Outputs ?? [], o => o.Port.Name,
                o => new InputDecl(o.Port.Name, o.Port.Term, o.Port.IsRequired, o.Port, o.Deferred));
            return decls;
        }

        Claim(decls, claimed, shape.Inputs, p => p.Name,
            p => new InputDecl(p.Name, terms.Read(p.Type.Name, TermSeam.Declaration, TermPosition.Input), p.IsRequired,
                IsExpression: p.Type.IsExpression, ScopeVariables: p.ScopeVariables, Text: p.Type.Name));
        if (shape.Flags.HasDynamicPorts)
            Claim(decls, claimed, StoredWorkflowDocument.PortList(node, StoredDocumentSchema.InputPortsKey), e => e.PortName, Dynamic);
        if (terms.Resolution(frame, node, shape) is { } resolved)
        {
            Claim(decls, claimed, resolved.Inputs, p => p.Name,
                p => new InputDecl(p.Name, terms.Read(p.Type.Name, TermSeam.Resolver, TermPosition.Input), p.IsRequired,
                    IsExpression: p.Type.IsExpression, Text: p.Type.Name));
        }

        return decls;
    }

    private InputDecl Dynamic(StoredPortTypeSite entry) =>
        new(entry.PortName, entry.Error is null ? terms.Read(entry.RawType, TermSeam.Stored, TermPosition.Input) : null, entry.IsRequired,
            IsExpression: entry.Error is null && PortValueType.Of(entry.RawType!).IsExpression, Text: entry.RawType);

    private static void Claim<T>(List<InputDecl> decls, HashSet<string> claimed, IEnumerable<T> ports, Func<T, string> name, Func<T, InputDecl> declare) =>
        decls.AddRange(ports.Where(p => claimed.Add(name(p))).Select(declare));
}
