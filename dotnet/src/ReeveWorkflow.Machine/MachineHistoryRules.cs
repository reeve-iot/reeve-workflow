using System.Diagnostics.CodeAnalysis;

namespace ReeveWorkflow.Machine;

/// <summary>The snake_case codes of the refusals of <see cref="MachineHistoryProjection"/>. Every one is a defect of the driver that hands over the events or the cursor, never of a workflow; the message says what the driver did.</summary>
[Experimental("RWMACHINE001")]
public static class MachineHistoryRules
{
    /// <summary>An event belongs to another attempt than the cursor's current one, or arrives before the run's first <see cref="RunStarted"/>. Hand the events of a commit to the projection in the order the core emitted them, with the cursor the previous commit returned.</summary>
    public const string AttemptMismatch = "machine_history_attempt_mismatch";

    /// <summary>A <see cref="RunStarted"/> is not the first attempt of a run that has not started, and not the attempt after one that ended with <see cref="RunFinished.WillRetry"/>.</summary>
    public const string AttemptOutOfOrder = "machine_history_attempt_out_of_order";

    /// <summary>A <see cref="RunStarted"/> of a later attempt names another execution than the run the cursor follows.</summary>
    public const string RunMismatch = "machine_history_run_mismatch";

    /// <summary>An event arrives after the run's last <see cref="RunFinished"/>, or the run was already closed.</summary>
    public const string RunEnded = "machine_history_run_ended";

    /// <summary>An event other than <see cref="RunStarted"/> arrives while the run waits for its next attempt.</summary>
    public const string RetryPending = "machine_history_retry_pending";

    /// <summary>A <see cref="NodeWoke"/> arrives for a run that is not waiting.</summary>
    public const string WakeWithoutWait = "machine_history_wake_without_wait";

    /// <summary>The run is closed from the ending of its last attempt and no attempt ended with a retry pending.</summary>
    public const string NoEndingToClose = "machine_history_no_ending_to_close";

    /// <summary>An event is of a type this library does not know.</summary>
    public const string EventUnknown = "machine_history_event_unknown";

    /// <summary>The run is closed from the ending of its last attempt after it waited; the core ends such a run with events of its own.</summary>
    public const string RunParked = "machine_history_run_parked";

    /// <summary>A stored cursor is not JSON, does not read as a cursor, or says something no cursor says.</summary>
    public const string CursorMalformed = "machine_history_cursor_malformed";
}

/// <summary>A refusal of <see cref="MachineHistoryProjection"/> or <see cref="MachineHistoryCursor"/>; <see cref="Code"/> is one of <see cref="MachineHistoryRules"/>.</summary>
[Experimental("RWMACHINE001")]
public sealed class MachineHistoryException : Exception
{
    /// <summary>Creates a refusal.</summary>
    public MachineHistoryException(string code, string message, Exception? inner = null) : base(message, inner) => Code = code;

    /// <summary>The refusal's code.</summary>
    public string Code { get; }
}
