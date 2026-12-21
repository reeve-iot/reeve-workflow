using System.Diagnostics.CodeAnalysis;

namespace ReeveWorkflow.Machine.Kernel;

/// <summary>The snake_case codes of the refusals of the driver kernel. Each is a case the kernel does not build a mechanism for: it stops and says what the operator can do.</summary>
[Experimental("RWMACHINE001")]
public static class MachineKernelRules
{
    /// <summary>A start that <see cref="MachineRunAdmissions.AdmitAsync"/> was given ends at <see cref="MachineCore.Start"/>, or emits events other than the single <see cref="RunStarted"/> that the history opening rebuilds from the image: a workflow with no block to run, or a container refused at its entry.
    /// Its outputs cannot be rebuilt without the program, so it is not admitted; the front door answers such a start itself.</summary>
    public const string RunEndsAtStart = "machine_run_ends_at_start";

    /// <summary>A leaf host answered <see langword="null"/> for a wake that is due, which a leaf runner never does; the wake cannot be applied and the kernel does not guess. Fix the leaf host: <see cref="IMachineLeafHost.ResumeAsync"/> answers an input for a wake that is due.</summary>
    public const string WakeNotAnswered = "machine_kernel_wake_not_answered";
}

/// <summary>A refusal of the driver kernel; <see cref="Code"/> is one of <see cref="MachineKernelRules"/>.</summary>
[Experimental("RWMACHINE001")]
public sealed class MachineKernelException : Exception
{
    /// <summary>Creates a refusal.</summary>
    public MachineKernelException(string code, string message, Exception? inner = null) : base(message, inner) => Code = code;

    /// <summary>The refusal's code.</summary>
    public string Code { get; }
}
