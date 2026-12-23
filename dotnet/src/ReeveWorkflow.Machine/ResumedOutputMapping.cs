using System.Text.Json;
using ReeveWorkflow.Abstractions;
using ReeveWorkflow.Core.Execution;

namespace ReeveWorkflow.Machine;

internal static class ResumedOutputMapping
{
    internal static IReadOnlyDictionary<string, object?> Map(
        IWorkflowResumedOutputs block, string outcomeJson, WorkflowBlockContext context, string blockTypeId)
    {
        using var outcome = JsonDocument.Parse(outcomeJson);
        IReadOnlyDictionary<string, object?>? built;
        try
        {
            built = block.ResumedOutputs(outcome.RootElement.Clone(), context);
        }
        catch (Exception ex) when (ex is not PersistedValueReadException and not OperationCanceledException)
        {
            var failure = WorkflowFailureCoding.Of(ex);
            throw new WorkflowResumedFaultException(failure.Code, failure.Category,
                $"Block '{blockTypeId}' could not build its resumed outputs: {ex.Message}");
        }

        return built ?? throw new WorkflowResumedFaultException(WorkflowErrorCodes.BlockFailed, null,
            $"Block '{blockTypeId}' answered no resumed outputs.");
    }
}
