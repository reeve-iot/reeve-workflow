using System.Text.Json;

namespace ReeveWorkflow.Machine.Tests.Support;

internal static class Observed
{
    public static IReadOnlyDictionary<string, JsonElement> Of(IReadOnlyDictionary<string, object?> values) =>
        JsonSerializer.SerializeToElement(values).EnumerateObject().ToDictionary(property => property.Name, property => property.Value.Clone());
}
