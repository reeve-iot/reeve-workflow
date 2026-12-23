using Microsoft.Extensions.DependencyInjection;
using ReeveWorkflow.Abstractions;
using ReeveWorkflow.Core.Compilation;
using ReeveWorkflow.Core.Execution;
using ReeveWorkflow.Core.Hosting;
using ReeveWorkflow.Core.Model;

namespace ReeveWorkflow.Machine;

internal static class RecordedNodeInputs
{
    internal static IReadOnlyDictionary<string, object?>? RecordedInputs(
        IServiceProvider services, CompiledNode node, IReadOnlyDictionary<string, object?>? inputs, WorkflowTraceMode traceMode)
    {
        if (inputs is null || traceMode != WorkflowTraceMode.Full)
            return inputs;
        var shown = MaskedInputs(services, node, inputs);
        if (ReferenceEquals(shown, inputs))
            return inputs;

        var recorded = new Dictionary<string, object?>(shown, StringComparer.Ordinal);
        foreach (var name in BlockSecrets.InputsOf(node))
        {
            if (recorded.TryGetValue(name, out var value) && value is IReadOnlyDictionary<string, string> map)
                recorded[name] = new PayloadSanitizer.PresentedValue([.. map]);
        }

        return recorded;
    }

    internal static IReadOnlyDictionary<string, object?> MaskedInputs(
        IServiceProvider services, CompiledNode node, IReadOnlyDictionary<string, object?> inputs)
    {
        var secretInputs = BlockSecrets.InputsOf(node);
        if (secretInputs.Count == 0)
            return inputs;

        var codec = services.GetService<IWorkflowSecretCodec>();
        var shown = new Dictionary<string, object?>(inputs, StringComparer.Ordinal);
        foreach (var name in secretInputs)
        {
            if (!inputs.TryGetValue(name, out var value) || value is not IReadOnlyDictionary<string, string> map)
                continue;
            var entries = new Dictionary<string, string>(map.Count, StringComparer.Ordinal);
            foreach (var (key, text) in map)
                entries[PayloadSanitizer.CutAtColon(key)] = WorkflowSecretEntries.IsMasked(codec, key, text) ? WorkflowSecretEntries.Masked : text;

            shown[name] = entries;
        }

        return shown;
    }
}
