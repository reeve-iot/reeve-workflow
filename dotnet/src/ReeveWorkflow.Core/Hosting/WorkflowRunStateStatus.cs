namespace ReeveWorkflow.Core.Hosting;

/// <summary>What the status column of a 1.x run-state row can say. Terminal: Completed, Failed, Cancelled.</summary>
public enum WorkflowRunStateStatus
{
    /// <summary>The row exists; no block has run yet.</summary>
    Pending,

    /// <summary>A replica is executing a block right now.</summary>
    Running,

    /// <summary>Parked on a timed wait, with a wake-up time.</summary>
    Sleeping,

    /// <summary>Parked on an external event, with the key that will match it.</summary>
    Waiting,

    /// <summary>Every block finished.</summary>
    Completed,

    /// <summary>A block or the engine failed, and the row says why.</summary>
    Failed,

    /// <summary>Stopped by an operator.</summary>
    Cancelled,

    /// <summary>Parked awaiting a continuation that a durable suspension row already promises. NOT reclaimable:
    /// recovery must never select it, or the continuation runs twice.</summary>
    Suspended
}
