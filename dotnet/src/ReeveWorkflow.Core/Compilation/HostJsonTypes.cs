using System.Collections.Concurrent;
using System.Diagnostics.CodeAnalysis;
using System.Text.Json.Serialization.Metadata;

namespace ReeveWorkflow.Core.Compilation;

internal static class HostJsonTypes
{
    private static readonly ConcurrentDictionary<Type, JsonTypeInfo> Known = new();

    internal static void Add(JsonTypeInfo info) => Known[info.Type] = info;

    internal static bool TryGet(Type type, [NotNullWhen(true)] out JsonTypeInfo? info) => Known.TryGetValue(type, out info);
}
