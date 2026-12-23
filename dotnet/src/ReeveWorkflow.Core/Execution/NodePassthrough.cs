using ReeveWorkflow.Core.Compilation;

namespace ReeveWorkflow.Core.Execution;

internal static class NodePassthrough
{
    internal static IReadOnlyDictionary<string, object?> Merge(
        CompiledNode node, IReadOnlyDictionary<string, object?> bound, IReadOnlyDictionary<string, object?> outputs)
    {
        if (node.Passthrough is not { Count: > 0 })
            return outputs;

        var mergedOutputs = new Dictionary<string, object?>(outputs);
        foreach (var name in node.Passthrough)
        {
            if (bound.TryGetValue(name, out var value) && !mergedOutputs.ContainsKey(name))
                mergedOutputs[name] = value;
        }

        return mergedOutputs;
    }
}
