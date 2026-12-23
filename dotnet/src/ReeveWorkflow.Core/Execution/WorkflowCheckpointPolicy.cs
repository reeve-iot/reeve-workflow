using System.Text.Json;
using ReeveWorkflow.Core.Model;

namespace ReeveWorkflow.Core.Execution;

/// <summary>A workflow's own answer to how often its runs write their state, stored as JSON on the workflow the
/// way its retry policy is.</summary>
/// <remarks><c>Mode</c> names one of <see cref="RunStateWriteModeKind"/>;
/// <c>HeartbeatSeconds</c> belongs to <see cref="RunStateWriteModeKind.Heartbeat"/> and to nothing else. The library
/// checks that a policy reads when a workflow is saved and runs nothing by it.</remarks>
public sealed class WorkflowCheckpointPolicy
{
    /// <summary>One of <see cref="RunStateWriteModeKind"/>, by name.</summary>
    public string? Mode { get; set; }

    /// <summary>How old the last write may be before the next block writes again, for
    /// <see cref="RunStateWriteModeKind.Heartbeat"/>. Required there, and meaningless anywhere else.</summary>
    public int? HeartbeatSeconds { get; set; }

    /// <summary>Reads a stored policy into the mode it names. Returns null when it read, and
    /// why it did not when it did not; <paramref name="mode"/> is null for both no policy and an unreadable one.</summary>
    public static string? Read(string? policyJson, JsonSerializerOptions jsonOptions, out RunStateWriteMode? mode)
    {
        mode = null;

        if (string.IsNullOrWhiteSpace(policyJson))
            return null;

        WorkflowCheckpointPolicy? policy;
        try
        {
            policy = JsonSerializer.Deserialize(policyJson, CoreJson.Refusing<WorkflowCheckpointPolicy>(jsonOptions));
        }
        catch (JsonException ex)
        {
            return $"CheckpointPolicyJson is not JSON this package reads: {ex.Message}";
        }

        if (policy is null)
            return "CheckpointPolicyJson is the literal null, which says nothing; leave the column empty instead.";

        if (!Enum.TryParse<RunStateWriteModeKind>(policy.Mode, ignoreCase: false, out var kind)
            || !Enum.IsDefined(kind)
            || !string.Equals(kind.ToString(), policy.Mode, StringComparison.Ordinal))
        {
            return $"CheckpointPolicyJson names the mode '{policy.Mode}', which is none of "
                + $"{string.Join(", ", Enum.GetNames<RunStateWriteModeKind>())}.";
        }

        if (kind != RunStateWriteModeKind.Heartbeat && policy.HeartbeatSeconds is not null)
            return $"CheckpointPolicyJson names the mode {kind}, which writes on no interval, and carries HeartbeatSeconds.";

        switch (kind)
        {
            case RunStateWriteModeKind.EveryBlock:
                mode = RunStateWriteMode.EveryBlock;
                return null;

            case RunStateWriteModeKind.BeforeNonIdempotentOnly:
                mode = RunStateWriteMode.BeforeNonIdempotentOnly;
                return null;

            case RunStateWriteModeKind.Heartbeat:
                if (policy.HeartbeatSeconds is not { } seconds)
                    return "CheckpointPolicyJson names the mode Heartbeat and no HeartbeatSeconds, so there is no interval to write on.";

                if (seconds <= 0)
                    return $"CheckpointPolicyJson's HeartbeatSeconds is {seconds}; an interval must be positive.";

                mode = RunStateWriteMode.Heartbeat(TimeSpan.FromSeconds(seconds));
                return null;

            default:
                return $"CheckpointPolicyJson names the mode {kind}, which this package has no reading for.";
        }
    }
}
