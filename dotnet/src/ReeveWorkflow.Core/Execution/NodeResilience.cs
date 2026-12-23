using ReeveWorkflow.Abstractions;
using ReeveWorkflow.Core.Compilation;
using ReeveWorkflow.Core.Hosting;
using ReeveWorkflow.Core.Model;

namespace ReeveWorkflow.Core.Execution;

internal static class NodeResilience
{
    private const int DefaultTimeoutSeconds = 30;
    private const int DefaultRetryCount = 3;
    private const double DefaultRetryBackoffSeconds = 1.0;
    private const int MaxResilienceSeconds = WorkflowGraphExecutorOptions.MaxResilienceSeconds;

    internal static (int? TimeoutSeconds, bool RetryEnabled, int RetryCount, double RetryBackoffSeconds,
        int? RetryCountIgnored, int EffectiveRetries) ReadResilience(
        ConfiguredResilience configured, string nodeId, IWorkflowBlockFactory factory, bool retryOnlyIdempotentBlocks,
        int? defaultContainerTimeoutSeconds) =>
        ReadResilience(
            configured, nodeId, factory.IsIdempotent, factory.SubCanvasNames.Count > 0, retryOnlyIdempotentBlocks,
            defaultContainerTimeoutSeconds);

    internal static (int? TimeoutSeconds, bool RetryEnabled, int RetryCount, double RetryBackoffSeconds,
        int? RetryCountIgnored, int EffectiveRetries) ReadResilience(
        ConfiguredResilience configured, string nodeId, bool isIdempotent, bool hasSubCanvases, bool retryOnlyIdempotentBlocks,
        int? defaultContainerTimeoutSeconds)
    {
        int? timeoutSeconds = configured.TimeoutSeconds is { } timeout
            ? timeout
            : hasSubCanvases ? defaultContainerTimeoutSeconds : DefaultTimeoutSeconds;
        var retryCount = configured.RetryCount ?? DefaultRetryCount;
        var retryBackoffSeconds = configured.RetryBackoffSeconds ?? DefaultRetryBackoffSeconds;

        bool retryEnabled;
        if (configured.RetryEnabled is { } configuredRetryEnabled)
        {
            retryEnabled = configuredRetryEnabled;
        }
        else
        {
            retryEnabled = !retryOnlyIdempotentBlocks || isIdempotent;
        }

        int? retryCountIgnored =
            !retryEnabled && configured.RetryEnabled is null && configured.RetryCount is not null && retryCount > 0
                ? retryCount
                : null;

        var effectiveRetries = retryEnabled && retryCount > 0 ? retryCount : 0;

        return (timeoutSeconds is { } t ? Math.Max(1, t) : null, retryEnabled, retryCount,
            Math.Max(0.0, retryBackoffSeconds), retryCountIgnored, effectiveRetries);
    }

    internal static void RefuseAWaitTheWalkCannotApply(
        int retries, double backoffSeconds, int? timeoutSeconds, string nodeId)
    {
        if (timeoutSeconds is { } deadline && deadline > MaxResilienceSeconds)
        {
            throw new InvalidWorkflowDefinitionException(
                $"node '{nodeId}' sets '{NodeConfig.ConfigTimeoutSeconds}' to {deadline}, and the longest deadline this "
                + $"engine can apply is {MaxResilienceSeconds} seconds (one day). A block that must run longer "
                + $"than that carries no '{NodeConfig.ConfigTimeoutSeconds}' at all.");
        }

        if (retries > 0 && backoffSeconds > MaxResilienceSeconds)
        {
            throw new InvalidWorkflowDefinitionException(
                $"node '{nodeId}' sets '{NodeConfig.ConfigRetryBackoffSeconds}' to {backoffSeconds}, and the longest retry "
                + $"delay this engine can apply is {MaxResilienceSeconds} seconds (one day).");
        }
    }
}
