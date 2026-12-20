using System.Text.Json;

namespace ReeveWorkflow.Machine;

internal static class MachineEquality
{
    public static bool Same<T>(IReadOnlyList<T>? left, IReadOnlyList<T>? right) =>
        ReferenceEquals(left, right) || (left is not null && right is not null && left.SequenceEqual(right));

    public static bool Same(IReadOnlyDictionary<string, JsonElement>? left, IReadOnlyDictionary<string, JsonElement>? right)
    {
        if (ReferenceEquals(left, right))
            return true;
        if (left is null || right is null || left.Count != right.Count)
            return false;
        foreach (var (key, value) in left)
        {
            if (!right.TryGetValue(key, out var other) || RunImageWaitRules.Canonical(value.GetRawText()) != RunImageWaitRules.Canonical(other.GetRawText()))
                return false;
        }

        return true;
    }

    public static int Count<T>(IReadOnlyCollection<T>? values) => values?.Count ?? -1;
}
