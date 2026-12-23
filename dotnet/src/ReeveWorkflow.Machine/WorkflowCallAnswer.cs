using System.Text.Json;
using ReeveWorkflow.Abstractions;
using ReeveWorkflow.Core.Execution;
using ReeveWorkflow.Core.Model;

namespace ReeveWorkflow.Machine;

internal static class WorkflowCallAnswer
{
    public static Dictionary<string, object?> Materialise(
        IEnumerable<KeyValuePair<string, object?>> answer, IReadOnlyDictionary<string, ClosedPortType> types)
    {
        var outputs = new Dictionary<string, object?>();
        foreach (var (name, value) in answer)
        {
            outputs[name] = value is not null && types.TryGetValue(name, out var type)
                && type.JsonTypeInfo is { } info && !type.ClrType.IsInstanceOfType(value)
                    ? ReadAs(value, info)
                    : value;
        }

        return outputs;
    }

    private static object? ReadAs(object value, System.Text.Json.Serialization.Metadata.JsonTypeInfo info)
    {
        try
        {
            return JsonSerializer.Deserialize(JsonSerializer.SerializeToElement(value, CoreJson.PlainAny), info);
        }
        catch (JsonException)
        {
            return value;
        }
    }
}
