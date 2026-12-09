using System.Text.Json.Serialization;

namespace ReeveWorkflow.Blocks;

[JsonSerializable(typeof(SubWorkflowBlock.SubWorkflowWait))]
internal sealed partial class BlocksJsonContext : JsonSerializerContext;
