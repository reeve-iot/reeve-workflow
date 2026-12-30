namespace ReeveWorkflow.Core.Hosting;

/// <summary>The snake_case codes of the refusals of <see cref="IMachineRunStore"/>.</summary>
public static class MachineRunStoreRules
{
    /// <summary>An admission names an execution id that is stored already. Nothing was written; a run is admitted once, so look the run up instead.</summary>
    public const string RunExists = "run_store_run_exists";

    /// <summary>A commit with the stored revision asks for a move the stored state does not allow. A defect of the driver: it commits from a state it has not read.</summary>
    public const string TransitionInvalid = "run_store_transition_invalid";

    /// <summary>A park names wait keys that are blank or repeated, a trigger with no key, or a sleep with a key. A defect of the driver; fix the keys it collects.</summary>
    public const string WaitKeysInvalid = "run_store_wait_keys_invalid";

    /// <summary>An admission names a workflow that does not exist. Nothing was written; admit runs of workflows that are stored.</summary>
    public const string WorkflowMissing = "run_store_workflow_missing";

    /// <summary>A commit, or an opening at a grant, carries a history batch for another run than the one it is for. A defect of the driver: it built the batch from another run's events. Refused before anything was staged.</summary>
    public const string HistoryRunMismatch = "run_store_history_run_mismatch";

    /// <summary>An opening returned a batch that opens no row, so a granted run would have no history row to write to. A defect of the caller's opening function: the first batch of a run carries its row.</summary>
    public const string OpeningNotOpened = "run_store_opening_not_opened";

    /// <summary>An admission carries no pinned version, or the same workflow version twice. A defect of the caller: an image always pins the versions of its root workflow and its callees, each once. Nothing was written.</summary>
    public const string PinsInvalid = "run_store_pins_invalid";

    /// <summary>A start failed after its run may have been stored, because the answer of the commit was lost or, in a store that decides in a second transaction, because that one failed. The next reconcile of the workflow decides and drives the run when it is there. Look the run up with <see cref="IMachineRunStore.FindAsync"/> before starting it again.</summary>
    public const string StartUnconfirmed = "run_store_start_unconfirmed";
}

/// <summary>A refusal of <see cref="IMachineRunStore"/>; <see cref="Code"/> is one of <see cref="MachineRunStoreRules"/>.</summary>
public sealed class MachineRunStoreException(string code, string message, Exception? inner) : Exception(message, inner)
{
    /// <summary>Creates a refusal that no other exception caused.</summary>
    public MachineRunStoreException(string code, string message) : this(code, message, null)
    {
    }

    /// <summary>The refusal's code.</summary>
    public string Code { get; } = code;
}
