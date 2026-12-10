using ReeveWorkflow.Core.Model;

namespace ReeveWorkflow.Core.Compilation;

internal sealed class BindingSources(CompilationContext context, BindingTerms terms)
{
    public EffectivePort? SourcePort(
        CanvasFrame frame, string sourceId, string output, IReadOnlyDictionary<string, WorkflowNodeDefinition> nodesById)
    {
        if (!nodesById.ContainsKey(sourceId))
            return null;
        var key = new NodeKey(frame.Path, sourceId);
        if (context.PortsUnresolved.Contains(key) || !context.Types.TryGetValue(key, out var types) || types.Outputs is null)
            return null;
        return types.Outputs.FirstOrDefault(p => p.Name == output);
    }

    public bool NamesNoOutput(
        CanvasFrame frame, string sourceId, string output, IReadOnlyDictionary<string, WorkflowNodeDefinition> nodesById)
    {
        var key = new NodeKey(frame.Path, sourceId);
        return nodesById.ContainsKey(sourceId) && context.Bound.ContainsKey(key) && !context.PortsUnresolved.Contains(key)
            && context.Types.TryGetValue(key, out var types) && types.Outputs is not null && types.Outputs.All(p => p.Name != output);
    }

    public void ReportUnknownSourceOutputs(NodeBinding binding)
    {
        if (!binding.Checks)
            return;
        foreach (var (sourceId, mapping) in binding.Mappings.Where(m => !m.Mapping.IsLiteral))
            ReportUnknownSourceOutput(binding.Frame, sourceId, mapping.SourceOutput, binding.NodesById);
    }

    private void ReportUnknownSourceOutput(
        CanvasFrame frame, string sourceId, string output, IReadOnlyDictionary<string, WorkflowNodeDefinition> nodesById)
    {
        if (!NamesNoOutput(frame, sourceId, output, nodesById))
            return;
        context.Diagnostics.Add(new CompilationDiagnostic(CompilationRules.WirePortUnknown,
            $"Node {terms.Named(frame, sourceId)} has no output '{output}'.", sourceId, output, frame.Path.Segments, context.Bound[new NodeKey(frame.Path, sourceId)].Source));
    }
}
