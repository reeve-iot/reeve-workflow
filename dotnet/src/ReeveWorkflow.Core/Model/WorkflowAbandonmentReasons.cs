namespace ReeveWorkflow.Core.Model;

/// <summary>Why a parked or recovering run was ended instead of carried on, as the stored history holds it. A machine or its host
/// writes <c>pinned_version_uncompilable</c>, <c>resume_value_invalid</c> and <c>scripting_denied</c>; the library writes none of the
/// others, which name endings that stored runs can carry.</summary>
public static class WorkflowAbandonmentReasons
{
    /// <summary>The pinned version's definition does not read as a graph; the detail is the version id.</summary>
    public const string PinnedVersionUnreadable = "pinned_version_unreadable";

    /// <summary>The pinned version is no longer stored; the detail is the version id.</summary>
    public const string PinnedVersionUnavailable = "pinned_version_unavailable";

    /// <summary>The pinned version no longer compiles under the current registry; the detail is the version id and the
    /// rules the compile refused it by.</summary>
    public const string PinnedVersionUncompilable = "pinned_version_uncompilable";

    /// <summary>A value of a parked run does not read back as its declared type; the detail names the payload, the node and the port.</summary>
    public const string ResumeValueInvalid = "resume_value_invalid";

    /// <summary>The journal entry of the run was gone.</summary>
    public const string JournalEntryMissing = "journal_entry_missing";

    /// <summary>The run's stored state had already ended.</summary>
    public const string RunStateEnded = "run_state_ended";

    /// <summary>The pinned version contains a privileged block (a script) and the workflow's owner no longer holds
    /// <see cref="ReeveWorkflow.Core.Hosting.WorkflowCapabilities.Scripting"/> when the run was to be re-entered; the detail is the
    /// version id. A host asks <see cref="ReeveWorkflow.Core.Execution.WorkflowScriptingGate"/> again on every re-entry and ends
    /// the run with this reason.</summary>
    public const string ScriptingDenied = "scripting_denied";
}
