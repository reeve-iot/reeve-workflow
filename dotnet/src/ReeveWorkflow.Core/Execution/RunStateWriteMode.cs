namespace ReeveWorkflow.Core.Execution;

/// <summary>The modes a workflow's checkpoint policy can name. The library checks that a policy reads when a workflow is saved
/// and runs nothing by it.</summary>
public sealed record RunStateWriteMode
{
    private RunStateWriteMode(RunStateWriteModeKind kind, TimeSpan? interval)
    {
        Kind = kind;
        Interval = interval;
    }

    /// <summary>Which of the three this is.</summary>
    public RunStateWriteModeKind Kind { get; }

    /// <summary>How old the last write may be before the next block writes again. Only for
    /// <see cref="RunStateWriteModeKind.Heartbeat"/>.</summary>
    public TimeSpan? Interval { get; }

    /// <summary>A write before every block. The default.</summary>
    public static RunStateWriteMode EveryBlock { get; } = new(RunStateWriteModeKind.EveryBlock, null);

    /// <summary>A write before the first block, before every block that is not idempotent, and before the block
    /// after one.</summary>
    public static RunStateWriteMode BeforeNonIdempotentOnly { get; } =
        new(RunStateWriteModeKind.BeforeNonIdempotentOnly, null);

    /// <summary>A write before a block only when the last one is at least <paramref name="interval"/> old.</summary>
    public static RunStateWriteMode Heartbeat(TimeSpan interval) =>
        interval > TimeSpan.Zero
            ? new(RunStateWriteModeKind.Heartbeat, interval)
            : throw new ArgumentOutOfRangeException(nameof(interval), interval, "A heartbeat interval must be positive.");
}

/// <summary>The three ways a run can write its row. See <see cref="RunStateWriteMode"/>.</summary>
public enum RunStateWriteModeKind
{
    /// <summary>See <see cref="RunStateWriteMode.EveryBlock"/>.</summary>
    EveryBlock,

    /// <summary>See <see cref="RunStateWriteMode.BeforeNonIdempotentOnly"/>.</summary>
    BeforeNonIdempotentOnly,

    /// <summary>See <see cref="RunStateWriteMode.Heartbeat"/>.</summary>
    Heartbeat
}
