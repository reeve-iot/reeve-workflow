using System.Collections.ObjectModel;
using System.Text.Json;

namespace ReeveWorkflow.Machine;

internal static class RunImageScrubbing
{
    public static byte[] WithoutValues(ReadOnlySpan<byte> utf8Json)
    {
        var image = RunImageSerializer.Deserialize(utf8Json);
        return RunImageSerializer.Serialize(image with
        {
            Parameters = ReadOnlyDictionary<string, JsonElement>.Empty,
            Trigger = null,
            LiveValues = [],
            Frames = [],
            Handlers = [],
            Skipped = [],
            LeafStates = [],
            Noted = [],
            Pending = new RunImageNotPending(),
            Restart = null,
            Ending = image.Ending is { Failure: { } failure } ending
                ? ending with { Failure = failure with { Message = WorkflowNodeFailureRules.CutMessage(failure.Message) } }
                : image.Ending,
        }).Utf8Json;
    }
}
