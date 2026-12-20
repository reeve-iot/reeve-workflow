using ReeveWorkflow.Core.Execution;

namespace ReeveWorkflow.Machine;

internal readonly record struct MachineResilience(
    int? TimeoutSeconds, int EffectiveRetries, int RetryCount, double BackoffSeconds, int? RetryCountIgnored)
{
    public static MachineResilience Of(MachineLeaf leaf, MachineBlockPolicy policy) => Of(leaf, policy, HasSubCanvases(leaf));

    public static MachineResilience OfContainer(MachineLeaf evaluation, MachineBlockPolicy policy) => Of(evaluation, policy, HasSubCanvases(evaluation));

    private static bool HasSubCanvases(MachineLeaf leaf) => leaf.Evaluates && leaf.Compiled.Shape.SubCanvasNames.Count > 0;

    private static MachineResilience Of(MachineLeaf leaf, MachineBlockPolicy policy, bool container)
    {
        var read = WorkflowGraphExecutor.ReadResilience(
            leaf.Compiled.Resilience, leaf.Node.NodeId, policy.IsIdempotent(leaf.BlockTypeId), container, policy.RetryOnlyIdempotentBlocks,
            policy.DefaultContainerTimeoutSeconds);
        return new MachineResilience(read.TimeoutSeconds, read.EffectiveRetries, read.RetryCount, read.RetryBackoffSeconds, read.RetryCountIgnored);
    }

    public TimeSpan? Timeout => TimeoutSeconds is { } seconds ? TimeSpan.FromSeconds(seconds) : null;

    public DateTimeOffset RetryNotBefore(DateTimeOffset now, int retriesDone)
    {
        if (BackoffSeconds == 0)
            return now;
        try
        {
            return now + TimeSpan.FromSeconds(BackoffSeconds * Math.Pow(2, retriesDone));
        }
        catch (Exception ex) when (ex is OverflowException or ArgumentOutOfRangeException)
        {
            throw new MachineStepException(MachineRules.ResilienceNotApplicable,
                $"The retry delay of retry {retriesDone + 1} ({BackoffSeconds} seconds doubled {retriesDone} times) is later than any instant a run can hold. "
                + "Lower the node's 'retryBackoffSeconds' or 'retryCount'.", ex);
        }
    }

    public static void Refuse(MachineLeaf leaf, MachineBlockPolicy policy, DateTimeOffset now)
    {
        if (!policy.Blocks.ContainsKey(leaf.BlockTypeId))
            throw new MachineStepException(MachineRules.BlockNotRegistered,
                $"No block is registered under '{leaf.BlockTypeId}', which node '{leaf.Node}' runs. Register the block, or run the workflow where it is.");

        if (leaf.IsCall && !policy.Blocks[leaf.BlockTypeId].IsStandardCall)
            throw new MachineStepException(MachineRules.CallFactoryNotStandard,
                $"Block '{leaf.BlockTypeId}', which node '{leaf.Node}' runs, calls another workflow and is not the SubWorkflow block of the standard blocks or one derived from it, which the machine core links. Run this workflow with the 1.x executor.");

        if (leaf.Evaluates && !leaf.IsCall && !policy.Blocks[leaf.BlockTypeId].IsStandard)
            throw new MachineStepException(MachineRules.ContainerFactoryNotStandard,
                $"Block '{leaf.BlockTypeId}', which node '{leaf.Node}' runs, holds sub-canvases and is not the container of the standard blocks, which the machine core lowers. Run this workflow with the 1.x executor.");

        if (leaf.Evaluates && BlockSecrets.InputsOf(leaf.Compiled).Count > 0)
            throw new MachineStepException(leaf.IsCall ? MachineRules.CallFactoryNotStandard : MachineRules.ContainerFactoryNotStandard,
                $"Block '{leaf.BlockTypeId}', which node '{leaf.Node}' runs, declares an input of secret values, and the machine core records the inputs of a container or a call without masking them. "
                + "Run this workflow with the 1.x executor, or use a block that holds no secret input there.");

        var resilience = Of(leaf, policy);
        try
        {
            WorkflowGraphExecutor.RefuseAWaitTheWalkCannotApply(
                resilience.EffectiveRetries, resilience.BackoffSeconds, resilience.TimeoutSeconds, leaf.Node.NodeId);
        }
        catch (InvalidWorkflowDefinitionException ex)
        {
            throw new MachineStepException(MachineRules.ResilienceNotApplicable, ex.Message, ex);
        }

        if (resilience.EffectiveRetries > 0 && resilience.BackoffSeconds > 0)
            _ = resilience.RetryNotBefore(now, resilience.EffectiveRetries - 1);
    }
}
