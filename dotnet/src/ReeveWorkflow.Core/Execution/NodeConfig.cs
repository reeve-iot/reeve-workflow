using System.Text.Json;
using ReeveWorkflow.Core.Compilation;
using ReeveWorkflow.Core.Model;

namespace ReeveWorkflow.Core.Execution;

internal static class NodeConfig
{
    internal const string ConfigTimeoutSeconds = "timeoutSeconds";
    internal const string ConfigRetryCount = "retryCount";
    internal const string ConfigRetryEnabled = "retryEnabled";
    internal const string ConfigRetryBackoffSeconds = "retryBackoffSeconds";

    internal static readonly IReadOnlySet<string> PollyConfigKeys = new HashSet<string>
    {
        ConfigTimeoutSeconds, ConfigRetryCount, ConfigRetryEnabled, ConfigRetryBackoffSeconds
    };

    internal const string DesignTimeConfigPrefix = "__";

    internal static Dictionary<string, object?> MergeConfigIntoInputs(
        IReadOnlyDictionary<string, object?> wiredInputs,
        IReadOnlyDictionary<string, JsonElement> config,
        CompiledNode compiled) =>
        MergeConfig(wiredInputs, config, (key, raw) => compiled.TryBindConfig(key, out var bound) ? bound : WorkflowGraphHelpers.JsonToValue(raw));

    internal static Dictionary<string, object?> MergeConfigBeforeCompile(
        IReadOnlyDictionary<string, object?> wiredInputs,
        IReadOnlyDictionary<string, JsonElement> config) =>
        MergeConfig(wiredInputs, config, (_, raw) => WorkflowGraphHelpers.JsonToValue(raw));

    private static Dictionary<string, object?> MergeConfig(
        IReadOnlyDictionary<string, object?> wiredInputs,
        IReadOnlyDictionary<string, JsonElement> config,
        Func<string, JsonElement, object?> valueOf)
    {
        var merged = new Dictionary<string, object?>(wiredInputs);
        foreach (var kvp in config)
        {
            if (merged.ContainsKey(kvp.Key) ||
                PollyConfigKeys.Contains(kvp.Key) ||
                kvp.Key.StartsWith(DesignTimeConfigPrefix, StringComparison.Ordinal))
            {
                continue;
            }

            merged[kvp.Key] = valueOf(kvp.Key, kvp.Value);
        }

        return merged;
    }

    internal static void MergeCompiledConfigIntoInputs(
        Dictionary<string, object?> wiredInputs, CompiledNode compiled)
    {
        for (var index = 0; index < compiled.InputNames.Count; index++)
        {
            var key = compiled.InputNames[index];
            if (!wiredInputs.ContainsKey(key) && compiled.TryBindConfig(key, out var value)) wiredInputs[key] = value;
        }
    }

    internal static Dictionary<string, object?> ResolveInputs(
        CompiledNode compiled, Dictionary<string, IReadOnlyDictionary<string, object?>> executedOutputs,
        HashSet<string>? wired = null)
    {
        var capacity = compiled.Inputs.Count;
        for (var index = 0; index < compiled.Incoming.Count; index++)
            capacity += compiled.Incoming[index].Mappings.Count;
        var inputs = new Dictionary<string, object?>(capacity, StringComparer.Ordinal);
        for (var index = 0; index < compiled.Incoming.Count; index++)
        {
            var edge = compiled.Incoming[index];
            WorkflowExecutionHelpers.ApplyMappings(inputs, edge.SourceNodeId, edge.Mappings, executedOutputs, compiled, wired);
        }
        return inputs;
    }
}
