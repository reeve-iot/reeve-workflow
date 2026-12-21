using System.Diagnostics.CodeAnalysis;

namespace ReeveWorkflow.Core.Hosting;

/// <summary>The snake_case codes of the refusals of <see cref="IMachineRunStore"/>.</summary>
[Experimental("RWMACHINE001")]
public static class MachineRunStoreRules
{
    /// <summary>An admission names an execution id that is stored already. Nothing was written; a run is admitted once, so look the run up instead.</summary>
    public const string RunExists = "run_store_run_exists";

    /// <summary>A commit with the stored revision asks for a move the stored state does not allow. A defect of the driver: it commits from a state it has not read.</summary>
    public const string TransitionInvalid = "run_store_transition_invalid";

    /// <summary>A park names wait keys that are blank or repeated, a trigger with no key, or a sleep with a key. A defect of the driver; fix the keys it collects.</summary>
    public const string WaitKeysInvalid = "run_store_wait_keys_invalid";
}

/// <summary>A refusal of <see cref="IMachineRunStore"/>; <see cref="Code"/> is one of <see cref="MachineRunStoreRules"/>.</summary>
[Experimental("RWMACHINE001")]
public sealed class MachineRunStoreException(string code, string message) : Exception(message)
{
    /// <summary>The refusal's code.</summary>
    public string Code { get; } = code;
}
