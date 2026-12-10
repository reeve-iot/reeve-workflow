using ReeveWorkflow.Abstractions;
using ReeveWorkflow.Core.Model;

namespace ReeveWorkflow.Core.Compilation;

internal sealed class BindingOutputs(BindingTerms terms)
{
    public List<EffectivePort> Of(NodeBinding binding)
    {
        var node = binding.Node;
        var outputs = Own(binding);
        outputs.AddRange((node.OutputPorts ?? []).Select(declared => terms.DeclaredOutput(declared.Name, declared.Type, binding.Shape.Flags.DeclaredOutputsCollect)));

        if (node.ErrorPolicy?.Policy == NodeErrorPolicy.EmitError && !WorkflowCompiler.IsExemptFromResilienceChecks(node)
            && outputs.All(p => p.Name != EffectivePorts.ErrorOutputName))
            outputs.Add(EffectivePort.Typed(EffectivePorts.ErrorOutputName, PortTerm.Atom("Json"), false, "Json"));

        foreach (var name in node.Passthrough ?? [])
        {
            if (outputs.All(p => p.Name != name) && binding.Inputs.FirstOrDefault(p => p.Name == name) is { } input)
                outputs.Add(input with { IsRequired = false });
        }

        return outputs;
    }

    private List<EffectivePort> Own(NodeBinding binding)
    {
        var shape = binding.Shape;
        if (binding.Node.BlockTypeId == WorkflowGraphHelpers.WorkflowInputBlockTypeId)
            return [.. binding.FrameTypes.Inputs ?? []];
        if (shape.Flags.PortsAreResolvedElsewhere)
        {
            return terms.Resolution(binding.Frame, binding.Node, shape) is { } resolved
                ? [.. resolved.Outputs.Select(p => terms.Closed(p.Name, p.Type.Name, TermSeam.Resolver, TermPosition.Output, false))]
                : [];
        }

        var outputs = shape.Outputs.Select(p => terms.Declared(p.Name, p.Type.Name, TermPosition.Output, false, binding.States)).ToList();
        if (shape.Flags.HasDynamicPorts)
        {
            outputs.AddRange(StoredWorkflowDocument.PortList(binding.Node, StoredDocumentSchema.OutputPortsKey)
                .Select(entry => terms.Closed(entry.PortName, entry.RawType, TermSeam.Stored, TermPosition.Output, false)));
        }

        return outputs;
    }
}
