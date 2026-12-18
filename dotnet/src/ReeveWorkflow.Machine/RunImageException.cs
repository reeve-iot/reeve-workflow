using System.Diagnostics.CodeAnalysis;

namespace ReeveWorkflow.Machine;

/// <summary>The snake_case codes of the refusals a <see cref="RunImage"/> and its values answer.</summary>
[Experimental("RWMACHINE001")]
public static class RunImageRules
{
    /// <summary>A leaf's output has no canonical JSON form (a non-finite number inside a collection or a map, a value its port term does not
    /// read back, or a value whose writer throws), so the node fails under its error policy. NaN, Infinity and a cycle on a typed port end earlier,
    /// at the 1.x output gate, with <c>block-output-type-mismatch</c>. For an arbitrary CLR object the refusal means that the
    /// value has no JSON form in this process; whether a type has JSON metadata can depend on how the process is built.</summary>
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

    /// <summary>A parameter the image holds is not one the program's input node declares.</summary>
    public const string ParameterUnknown = "run_image_parameter_unknown";

    /// <summary>A payload key of the stored trigger has no term, or its term spelling is not one the vocabulary resolves.</summary>
    public const string TermUnresolvable = "run_image_term_unresolvable";

    /// <summary>The image names a live value, a skipped node, a leaf state or a pinned version more than once.</summary>
    public const string EntryRepeated = "run_image_entry_repeated";

    /// <summary>The image's instruction pointer is outside the program.</summary>
    public const string IpOutsideProgram = "run_image_ip_outside_program";
}

/// <summary>A run image, or a value going into one, that the machine refuses. <see cref="Code"/> is one of
/// <see cref="RunImageRules"/>, or <see cref="MachineRules.ImageFrameMismatch"/> for an image whose frames are not the containers around its instruction pointer; the message says what the operator can do.</summary>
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
