using System.Text;
using System.Text.Json;
using ReeveWorkflow.Abstractions;
using ReeveWorkflow.Core.Model;

namespace ReeveWorkflow.Core.Execution;

internal static class DefaultOutputsJson
{
    internal static Dictionary<string, object?> Read(string? json, out string? unparsed)
    {
        unparsed = null;
        var defaultOutputs = new Dictionary<string, object?>();
        if (string.IsNullOrWhiteSpace(json))
            return defaultOutputs;

        try
        {
            using var doc = JsonMembers.Parse(Encoding.UTF8.GetBytes(json));
            foreach (var prop in doc.RootElement.EnumerateObject())
            {
                object? value = prop.Value.ValueKind switch
                {
                    JsonValueKind.String => prop.Value.GetString(),
                    JsonValueKind.Number => prop.Value.TryGetInt32(out var i) ? i : prop.Value.GetDouble(),
                    JsonValueKind.True => true,
                    JsonValueKind.False => false,
                    JsonValueKind.Null => null,
                    JsonValueKind.Object => prop.Value.Deserialize(CoreJson.Info<Dictionary<string, object?>>()),
                    _ => prop.Value.Clone()
                };
                defaultOutputs[prop.Name] = value;
            }
        }
        catch (Exception parseEx)
        {
            unparsed = parseEx.Message;
            defaultOutputs.Clear();
        }

        return defaultOutputs;
    }
}
