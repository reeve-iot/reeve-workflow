using System.Text.Json;
using ReeveWorkflow.Core.Execution;

namespace ReeveWorkflow.Machine;

internal static class MachineObserved
{
    public static IReadOnlyDictionary<string, JsonElement>? Cut(IReadOnlyDictionary<string, object?>? values, int maxPayloadValueBytes)
    {
        if (values is null || PayloadSanitizer.SerializeAndSanitize(values, maxPayloadValueBytes) is not { } json)
            return null;
        return RunImageWaitRules.ObjectOf(RunImageWaitRules.Canonical(json));
    }

    public static string Json(IReadOnlyDictionary<string, JsonElement>? values) =>
        values is { Count: > 0 } ? RunImageWaitRules.CanonicalObject(values) : "{}";

    public static IReadOnlyDictionary<string, JsonElement>? Map(string observedJson) =>
        observedJson == "{}" ? null : RunImageWaitRules.ObjectOf(observedJson);
}
