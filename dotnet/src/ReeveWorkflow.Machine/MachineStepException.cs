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

    /// <summary>The run's next attempt was begun before its backoff was over.</summary>
    public const string AttemptNotDue = "machine_attempt_not_due";

    /// <summary>A restart point holds a fault the machine does not write: away from a leaf whose block waits by contract.</summary>
    public const string RestartFaultInvalid = "machine_restart_fault_invalid";

    /// <summary>A wait was reported timed out before its timeout.</summary>
    public const string WaitNotDue = "machine_wait_not_due";

    /// <summary>A leaf that was started before its run was resumed is not idempotent, so it cannot start again.</summary>
    public const string RecoveryNotIdempotent = "machine_recovery_not_idempotent";

    /// <summary>A node's timeout or retry delay is one the machine cannot apply.</summary>
    public const string ResilienceNotApplicable = "machine_resilience_not_applicable";

    /// <summary>A block type the program runs is not registered.</summary>
    public const string BlockNotRegistered = "machine_block_not_registered";

    /// <summary>A block asked to suspend the run with the 1.x suspend exception and does not implement the leaf wait contract, which the machine holds.</summary>
    public const string BlockSuspends = "machine_block_suspends";

    /// <summary>A leaf runs a container block whose factory is not the one of the standard blocks, which the machine lowers by block type id.</summary>
    public const string ContainerFactoryNotStandard = "machine_container_factory_not_standard";

    /// <summary>A call node runs a block that is not the SubWorkflow block of the standard blocks or one derived from it, which the machine links by block type id.</summary>
    public const string CallFactoryNotStandard = "machine_call_factory_not_standard";

    /// <summary>A container or a call node runs a block that declares an input of secret values, which the core cannot mask in the inputs it records.</summary>
    public const string SecretInputNotMaskable = "machine_secret_input_not_maskable";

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

    /// <summary>The wait has already timed out, so a wake that arrives after it is refused; the timeout is applied instead.</summary>
    public const string WaitAlreadyTimedOut = "machine_wait_already_timed_out";

    /// <summary>An answer to a wait says the call that built it began before the wait began or after the instant the core applies it, or a leaf that does not wait carries such an instant.</summary>
    public const string WakeAskedOutsideTheWait = "machine_wake_asked_outside_the_wait";

    /// <summary>A wait the leaf asked for is not canonical: a blank or repeated key, a timeout or interval that is not positive, host data that is not canonical JSON.</summary>
    public const string WaitSpecInvalid = "machine_wait_spec_invalid";

    /// <summary>A leaf asked to wait and its block is neither a durable sleep nor a block that implements the leaf wait contract.</summary>
    public const string BlockCannotWait = "machine_block_cannot_wait";

    /// <summary>The block a run waits at is not what the wait says: it lost the leaf wait contract or its place in the host's list of durable sleeps while the run waited.</summary>
    public const string WaitBlockChanged = "machine_wait_block_changed";

    /// <summary>A delivery names a key the wait does not wait for.</summary>
    public const string WakeKeyUnknown = "machine_wake_key_unknown";

    /// <summary>A leaf runner was asked to run a node that is not a leaf of the program: a container or a boundary node has no context. The driver asked the wrong question; ask <see cref="MachineCore.Decide"/> which leaf to run.</summary>
    public const string ContextNotALeaf = "machine_context_not_a_leaf";

    /// <summary>A host lookup failed while the outputs of a wake that is already answered were prepared; the driver decides what to do.</summary>
    public const string WakeLookupFailed = "machine_wake_lookup_failed";
}

/// <summary>A transition the machine refuses, or a leaf host refuses a wake with. <see cref="Code"/> is one of <see cref="MachineRules"/> or the host's own; the message says what the operator can do.</summary>
[Experimental("RWMACHINE001")]
public sealed class MachineStepException(string code, string message, Exception? inner = null) : Exception(message, inner)
{
    public string Code { get; } = code;
}
