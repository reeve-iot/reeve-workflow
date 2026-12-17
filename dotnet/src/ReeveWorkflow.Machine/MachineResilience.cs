using ReeveWorkflow.Core.Execution;

namespace ReeveWorkflow.Machine;

internal readonly record struct MachineResilience(
    int TimeoutSeconds, int EffectiveRetries, int RetryCount, double BackoffSeconds, int? RetryCountIgnored)
{
    public static MachineResilience Of(MachineLeaf leaf, MachineBlockPolicy policy)
    {
        var read = WorkflowGraphExecutor.ReadResilience(
            leaf.Compiled.Resilience, leaf.Node.NodeId, policy.IsIdempotent(leaf.BlockTypeId), false, policy.RetryOnlyIdempotentBlocks, null);
        return new MachineResilience(read.TimeoutSeconds ?? 0, read.EffectiveRetries, read.RetryCount, read.RetryBackoffSeconds, read.RetryCountIgnored);
    }

    public TimeSpan Timeout => TimeSpan.FromSeconds(TimeoutSeconds);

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

        if (policy.Blocks[leaf.BlockTypeId].IsDurableSleep)
            throw new MachineStepException(MachineRules.DurableSleepNotLowered,
                $"Block '{leaf.BlockTypeId}', which node '{leaf.Node}' runs, is a durable sleep. The machine runs it as a wait once the lowering of durable sleeps (M9) is built, and does not run it before. Run this workflow with the 1.x executor.");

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
