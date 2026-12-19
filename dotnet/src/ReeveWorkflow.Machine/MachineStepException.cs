using System.Diagnostics.CodeAnalysis;

namespace ReeveWorkflow.Machine;

/// <summary>The snake_case codes of the refusals <see cref="MachineCore"/> answers.</summary>
[Experimental("RWMACHINE001")]
public static class MachineRules
{
    /// <summary>The instruction pointer is on an instruction the machine does not execute yet.</summary>
    public const string InstructionNotExecutable = "machine_instruction_not_executable";

    /// <summary>The image rests on the end instruction or on a skipped leaf, which only a hand-built image does.</summary>
    public const string ImageNotSettled = "machine_image_not_settled";

    /// <summary>The node an input or the pending state names is not the leaf the instruction pointer is at.</summary>
    public const string ImagePendingMismatch = "machine_image_pending_mismatch";

    /// <summary>The input does not fit the image's pending state.</summary>
    public const string InputNotExpected = "machine_input_not_expected";

    /// <summary>A leaf was started before its backoff or its attempt's start time.</summary>
    public const string LeafNotDue = "machine_leaf_not_due";

    /// <summary>A leaf was reported timed out before its deadline.</summary>
    public const string TimeoutNotDue = "machine_timeout_not_due";

    /// <summary>The run was reported past its deadline before it.</summary>
    public const string DeadlineNotDue = "machine_deadline_not_due";

    /// <summary>A wait was reported timed out before its timeout.</summary>
    public const string WaitNotDue = "machine_wait_not_due";

    /// <summary>A leaf that was started before its run was resumed is not idempotent, so it cannot start again.</summary>
    public const string RecoveryNotIdempotent = "machine_recovery_not_idempotent";

    /// <summary>A node's timeout or retry delay is one the machine cannot apply.</summary>
    public const string ResilienceNotApplicable = "machine_resilience_not_applicable";

    /// <summary>A block type the program runs is not registered.</summary>
    public const string BlockNotRegistered = "machine_block_not_registered";

    /// <summary>A leaf runs a block the host lists as a durable sleep, which the machine does not lower to a wait yet.</summary>
    public const string DurableSleepNotLowered = "machine_durable_sleep_not_lowered";

    /// <summary>A block asked to suspend, which the machine cannot hold yet.</summary>
    public const string BlockSuspends = "machine_block_suspends";

    /// <summary>A leaf runs a container block whose factory is not the one of the standard blocks, which the machine lowers by block type id.</summary>
    public const string ContainerFactoryNotStandard = "machine_container_factory_not_standard";

    /// <summary>A call node runs a block that is not the SubWorkflow block of the standard blocks or one derived from it, which the machine links by block type id.</summary>
    public const string CallFactoryNotStandard = "machine_call_factory_not_standard";

    /// <summary>A program that calls another workflow was given to a leaf runner built without the host's compilation options, which hold the type vocabulary the call's arguments are read in. The runner refuses it before the run starts.</summary>
    public const string CallVocabularyMissing = "machine_call_vocabulary_missing";

    /// <summary>The frames of the image are not the containers the instruction pointer is inside.</summary>
    public const string ImageFrameMismatch = "machine_image_frame_mismatch";

    /// <summary>The run image's active handlers are not the TryCatch nodes around its instruction pointer, or a handler's phase or slots do not fit where the instruction pointer is.</summary>
    public const string ImageHandlerMismatch = "machine_image_handler_mismatch";

    /// <summary>A region was reported past its deadline before it.</summary>
    public const string RegionDeadlineNotDue = "machine_region_deadline_not_due";

    /// <summary>A region was restarted before its retry backoff was over, or when it is not in backoff.</summary>
    public const string RegionNotDue = "machine_region_not_due";

    /// <summary>A leaf inside a container asked to wait, which the machine cannot hold yet.</summary>
    public const string WaitInRegion = "machine_wait_in_region";

    /// <summary>The failure code of a wait that ran past its timeout.</summary>
    public const string WaitTimedOut = "wait_timed_out";
}

/// <summary>A transition the machine refuses. <see cref="Code"/> is one of <see cref="MachineRules"/>; the message says what the operator can do.</summary>
[Experimental("RWMACHINE001")]
public sealed class MachineStepException(string code, string message, Exception? inner = null) : Exception(message, inner)
{
    public string Code { get; } = code;
}
