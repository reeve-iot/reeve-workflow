using System.Text.Json.Serialization;

namespace ReeveWorkflow.Debug;

[JsonSourceGenerationOptions(PropertyNameCaseInsensitive = true)]
[JsonSerializable(typeof(WorkflowDebugSessionBlob))]
[JsonSerializable(typeof(WorkflowDebugSnapshotBlob))]
[JsonSerializable(typeof(WorkflowDebugSnapshotResponse))]
[JsonSerializable(typeof(IReadOnlyList<string>))]
[JsonSerializable(typeof(List<string>))]
[JsonSerializable(typeof(string?[]))]
internal sealed partial class DebugJsonContext : JsonSerializerContext;
