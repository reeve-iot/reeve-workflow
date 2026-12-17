using System.Diagnostics.CodeAnalysis;

namespace ReeveWorkflow.Machine;

/// <summary>The snake_case codes of the refusals a <see cref="RunImage"/> and its values answer.</summary>
[Experimental("RWMACHINE001")]
public static class RunImageRules
{
    /// <summary>A leaf's output has no canonical JSON form (NaN, Infinity, a cycle, a value no JSON metadata describes, or a value its
    /// port term does not read back), so the node fails under its error policy.</summary>
    public const string OutputNotCanonical = "output_not_canonical";

    /// <summary>A parameter or the trigger envelope has no canonical JSON form.</summary>
    public const string ConstantNotCanonical = "run_image_constant_not_canonical";

    /// <summary>The image's fingerprint is not the fingerprint of the program it is read against.</summary>
    public const string ProgramMismatch = "run_image_program_mismatch";

    /// <summary>The bytes are not JSON, or the format tag is missing or is not the one this library reads, or the image does not read.</summary>
    public const string FormatUnknown = "run_image_format_unknown";

    /// <summary>A live value names a node that is not a leaf of the program, or an output the node does not write.</summary>
    public const string LiveValueUnknown = "run_image_live_value_unknown";

    /// <summary>A stored value does not read as a value of its port term.</summary>
    public const string ValueUnreadable = "run_image_value_unreadable";

    /// <summary>The image's instruction pointer is outside the program.</summary>
    public const string IpOutsideProgram = "run_image_ip_outside_program";
}

/// <summary>A run image, or a value going into one, that the machine refuses. <see cref="Code"/> is one of
/// <see cref="RunImageRules"/>; the message says what the operator can do.</summary>
[Experimental("RWMACHINE001")]
public sealed class RunImageException : Exception
{
    public RunImageException(string code, string message, Exception? inner = null) : base(message, inner) => Code = code;

    public RunImageException(string code, MachineNodePath? node, string? port, string message, Exception? inner = null)
        : base(message, inner)
    {
        Code = code;
        Node = node;
        Port = port;
    }

    /// <summary>The refusal's code.</summary>
    public string Code { get; }

    /// <summary>The node the refusal is about; null when it is about the image as a whole.</summary>
    public MachineNodePath? Node { get; }

    /// <summary>The port or parameter the refusal is about, when it is about one.</summary>
    public string? Port { get; }
}
