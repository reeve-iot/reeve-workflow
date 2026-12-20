using System.Diagnostics.CodeAnalysis;
using System.Text.Json;
using ReeveWorkflow.Abstractions;
using ReeveWorkflow.Core.Compilation;
using ReeveWorkflow.Core.Execution;

namespace ReeveWorkflow.Machine;

/// <summary>Values written as the canonical JSON of their port terms and, straight back, as the typed values a later leaf sees.
/// Both come out of the persisted-value codec, so a value in memory is always equal to the one a resumed run reads from an image.</summary>
/// <param name="Json">The canonical JSON of each output, by port.</param>
/// <param name="Values">The value each output reads back as, by port.</param>
internal sealed record RunImageCanonicalValues(
    IReadOnlyDictionary<string, JsonElement> Json, IReadOnlyDictionary<string, object?> Values);

/// <summary>Moves values into and out of a <see cref="RunImage"/> through the persisted-value codec the 1.x checkpoint uses.</summary>
[Experimental("RWMACHINE001")]
public static class RunImageValues
{
    private const string Path = "run image";

    /// <summary>Writes the outputs of the leaf at <paramref name="node"/> as canonical JSON through the leaf's compiled output terms,
    /// and reads them straight back. A key that is not one of the node's output names is dropped, as the 1.x output gate drops it.</summary>
    /// <exception cref="RunImageException">The program writes no value at <paramref name="node"/> (<see cref="RunImageRules.LiveValueUnknown"/>).</exception>
    /// <exception cref="RunImageException">An output has no canonical form (<see cref="RunImageRules.OutputNotCanonical"/>); the
    /// exception names the node and the port, and the node fails under its error policy.</exception>
    internal static RunImageCanonicalValues Canonicalize(
        MachineProgram program, MachineNodePath node, IReadOnlyDictionary<string, object?> outputs)
    {
        ArgumentNullException.ThrowIfNull(program);
        ArgumentNullException.ThrowIfNull(node);
        ArgumentNullException.ThrowIfNull(outputs);
        var schema = program.SchemaOf(node) ?? throw new RunImageException(RunImageRules.LiveValueUnknown, node, null, $"The program writes no value at '{node}'. Discard the image and start the run again.");
        var (json, values) = WriteAndRead(schema, outputs, (port, ex) => new RunImageException(
            RunImageRules.OutputNotCanonical, node, port,
            $"Output '{port}' of node '{node}' has no canonical JSON form: {Reason(ex)} "
            + "Make the block write a finite number, a value without cycles, or a value of the output's port type.", ex));
        return new RunImageCanonicalValues(json, values);
    }

    /// <summary>Writes the run's parameters as canonical JSON through the root canvas's input node, and reads them straight back.</summary>
    /// <exception cref="RunImageException">A parameter has no canonical form (<see cref="RunImageRules.ConstantNotCanonical"/>).</exception>
    internal static RunImageCanonicalValues CanonicalizeParameters(
        MachineProgram program, IReadOnlyDictionary<string, object?> parameters)
    {
        ArgumentNullException.ThrowIfNull(program);
        ArgumentNullException.ThrowIfNull(parameters);
        if (program.ParameterNode is not { } input)
        {
            if (parameters.Count == 0)
                return new RunImageCanonicalValues(new Dictionary<string, JsonElement>(), new Dictionary<string, object?>());
            throw new ArgumentException("The program has no input node, so it takes no parameters.", nameof(parameters));
        }

        var (json, values) = WriteAndRead(program.Parameters!, parameters, (name, ex) => new RunImageException(
            RunImageRules.ConstantNotCanonical, null, name,
            $"Parameter '{name}' has no canonical JSON form: {Reason(ex)} Start the run with a value of the parameter's type.", ex));
        return new RunImageCanonicalValues(json, values);
    }

    /// <summary>Writes the trigger envelope as canonical JSON through the terms the envelope carries, payload keys in ordinal order, and
    /// reads it straight back. Both are null for a run no trigger started.</summary>
    /// <exception cref="RunImageException">The envelope has no canonical form (<see cref="RunImageRules.ConstantNotCanonical"/>).</exception>
    internal static (RunImageTrigger? Trigger, TriggerEnvelope? Envelope) CanonicalizeTrigger(Guid? triggerId, TriggerEnvelope? envelope)
    {
        if (!triggerId.HasValue && envelope is null)
            return (null, null);
        try
        {
            var ordered = envelope is null
                ? null
                : new TriggerEnvelope(envelope.FiredAtUtc, new SortedDictionary<string, object?>(
                    envelope.Payload.ToDictionary(), StringComparer.Ordinal)) { Terms = envelope.Terms };
            var text = PersistedValueCodec.WriteTriggerEnvelope(triggerId, ordered);
            var terms = ordered?.Terms;
            var (_, read) = PersistedValueCodec.ReadTriggerEnvelope(text, name => terms?.GetValueOrDefault(name));
            using var document = JsonDocument.Parse(text);
            var spelled = new SortedDictionary<string, string>(StringComparer.Ordinal);
            foreach (var key in ordered?.Payload.Keys ?? [])
                spelled[key] = terms![key].Term.ToString();
            return (new RunImageTrigger(document.RootElement.Clone(), spelled), read);
        }
        catch (Exception ex) when (ex is not (OperationCanceledException or OutOfMemoryException))
        {
            throw new RunImageException(RunImageRules.ConstantNotCanonical,
                $"The trigger envelope has no canonical JSON form: {Reason(ex)} Deliver the trigger with finite numbers and values of its payload terms.", ex);
        }
    }

    /// <summary>The id of the trigger that started the run, or null for a run no trigger started or one the trigger had no id for.</summary>
    /// <exception cref="RunImageException">The trigger envelope does not read (<see cref="RunImageRules.ValueUnreadable"/>).</exception>
    internal static Guid? TriggerIdOf(RunImage image)
    {
        if (image.Trigger is not { } trigger)
            return null;
        try
        {
            return PersistedValueCodec.ReadTriggerEnvelope(trigger.Envelope.GetRawText(), _ => null).TriggerId;
        }
        catch (Exception ex) when (ex is PersistedPayloadException or JsonException)
        {
            throw new RunImageException(RunImageRules.ValueUnreadable,
                "The run image's trigger envelope has no readable trigger id. Discard the image.", ex);
        }
    }

    internal static IReadOnlyDictionary<string, JsonElement> WriteRunOutputs(
        IReadOnlyDictionary<string, object?> outputs, IReadOnlyDictionary<string, ClosedPortType?> types) =>
        RunImageWaitRules.ObjectOf(PersistedValueCodec.WriteAnswer(outputs, types));

    /// <summary>Reads the outputs of a finished run, <see cref="MachineOutcome.Completed.Outputs"/>, back as the values the 1.x run returns: a port the root workflow declares by its closed type, and an output with no declared type as
    /// the plain value 1.x reads an untyped answer as. Every name in <paramref name="outputs"/> is read.</summary>
    /// <exception cref="RunImageException">An output does not read as its type (<see cref="RunImageRules.ValueUnreadable"/>).</exception>
    public static IReadOnlyDictionary<string, object?> ReadRunOutputs(MachineProgram program, IReadOnlyDictionary<string, JsonElement> outputs)
    {
        ArgumentNullException.ThrowIfNull(program);
        ArgumentNullException.ThrowIfNull(outputs);
        var types = program.Instructions.OfType<MachineEnd>().Single().OutputTypes;
        var read = new Dictionary<string, object?>(StringComparer.Ordinal);
        foreach (var (name, value) in outputs)
        {
            try
            {
                read[name] = types.GetValueOrDefault(name) is { } type
                    ? PersistedValueCodec.Read(type, value, "outputs", null, name)
                    : PersistedValueCodec.UntypedAny(value);
            }
            catch (PersistedPayloadException ex)
            {
                throw new RunImageException(RunImageRules.ValueUnreadable, null, name,
                    $"Output '{name}' of the run does not read as its type: {ex.Message} Read outputs only with the program that wrote them.", ex);
            }
        }

        return read;
    }

    /// <summary>Checks that <paramref name="image"/> was written for <paramref name="program"/>.</summary>
    /// <exception cref="RunImageException">The fingerprints differ (<see cref="RunImageRules.ProgramMismatch"/>).</exception>
    public static void Verify(RunImage image, MachineProgram program)
    {
        ArgumentNullException.ThrowIfNull(image);
        ArgumentNullException.ThrowIfNull(program);
        if (!string.Equals(image.ProgramFingerprint, program.Fingerprint, StringComparison.Ordinal))
            throw new RunImageException(RunImageRules.ProgramMismatch,
                $"The run image belongs to the program {image.ProgramFingerprint}, not to {program.Fingerprint}. "
                + "The workflow or one of its blocks changed since the run began; resume the run on the program that wrote it, or end it.");
    }

    /// <summary>The image with only the live values the program keeps at its instruction pointer: those in the liveness set before that
    /// instruction. A key that names a whole node keeps every output of the node.</summary>
    /// <exception cref="RunImageException">The fingerprints differ, or the instruction pointer is outside the program.</exception>
    internal static RunImage Trim(RunImage image, MachineProgram program)
    {
        Verify(image, program);
        if (image.Ip < 0 || image.Ip >= program.Instructions.Count)
            throw new RunImageException(RunImageRules.IpOutsideProgram,
                $"The run image is at instruction {image.Ip}, and the program has {program.Instructions.Count}. Discard the image and start the run again.");
        var live = program.Liveness[image.Ip].LiveIn;
        return image with
        {
            LiveValues =
            [
                .. image.LiveValues.Where(value =>
                {
                    var key = value.Key;
                    return live.Any(kept => kept.Node.Equals(key.Node) && (kept.Output is null || string.Equals(kept.Output, key.Output, StringComparison.Ordinal)));
                }),
            ],
        };
    }

    /// <summary>The live values of <paramref name="image"/>, each read as a value of the port term of the leaf that wrote it.</summary>
    /// <exception cref="RunImageException">The fingerprints differ; a value names a node that is not a leaf of the program or an output the
    /// node does not write (<see cref="RunImageRules.LiveValueUnknown"/>); or a value does not read as its term
    /// (<see cref="RunImageRules.ValueUnreadable"/>).</exception>
    internal static IReadOnlyDictionary<MachineValueKey, object?> ReadLiveValues(RunImage image, MachineProgram program)
    {
        Verify(image, program);
        var result = new Dictionary<MachineValueKey, object?>();
        foreach (var byNode in image.LiveValues.GroupBy(value => value.Node.ToMachine()))
        {
            var schema = CheckKnown(program, byNode.Key, byNode);
            var read = ReadOutputs(schema, byNode.ToDictionary(value => value.Output, value => value.Value), byNode.Key);
            foreach (var (port, typed) in read)
                result[new MachineValueKey(byNode.Key, port)] = typed;
        }

        return result;
    }

    /// <summary>The parameters of <paramref name="image"/>, each read as a value of the term its input node declares.</summary>
    /// <exception cref="RunImageException">The fingerprints differ, or a parameter does not read (<see cref="RunImageRules.ValueUnreadable"/>).</exception>
    public static IReadOnlyDictionary<string, object?> ReadParameters(RunImage image, MachineProgram program)
    {
        Verify(image, program);
        if (program.ParameterNode is not { } input)
        {
            return image.Parameters.Count == 0
                ? new Dictionary<string, object?>()
                : throw new RunImageException(RunImageRules.ValueUnreadable, null, image.Parameters.Keys.First(),
                    "The run image holds parameters, and the program has no input node. Discard the image and start the run again.");
        }

        if (image.Parameters.Keys.FirstOrDefault(name => !input.OutputNames.Contains(name)) is { } unknown)
            throw new RunImageException(RunImageRules.ParameterUnknown, null, unknown,
                $"The run image holds parameter '{unknown}', which the workflow does not declare. Discard the image and start the run again.");
        return ReadOutputs(program.Parameters!, image.Parameters, null);
    }

    /// <summary>The trigger of <paramref name="image"/>, each payload value read through the term the image spells for its key,
    /// resolved in <paramref name="vocabulary"/>, the vocabulary the workflow was compiled with.</summary>
    /// <exception cref="RunImageException">A payload key has no term, or a spelling does not resolve
    /// (<see cref="RunImageRules.TermUnresolvable"/>); or the envelope does not read (<see cref="RunImageRules.ValueUnreadable"/>).</exception>
    public static (Guid? TriggerId, TriggerEnvelope? Envelope) ReadTrigger(RunImage image, WorkflowTypeVocabulary vocabulary)
    {
        ArgumentNullException.ThrowIfNull(image);
        ArgumentNullException.ThrowIfNull(vocabulary);
        if (image.Trigger is not { } trigger)
            return (null, null);
        var terms = new Dictionary<string, ClosedPortType>(StringComparer.Ordinal);
        foreach (var (key, spelling) in trigger.Terms)
        {
            terms[key] = PortTerm.TryParse(spelling, PortTermGrammar.Document, out var term, out _) && vocabulary.ClosedTypeOf(term) is { } closed
                ? closed
                : throw new RunImageException(RunImageRules.TermUnresolvable, null, key,
                    $"The run image spells the type of trigger payload '{key}' as '{spelling}', which the vocabulary does not resolve. "
                    + "Read the image with the vocabulary the workflow was compiled with, or discard it.");
        }

        if (trigger.Envelope.ValueKind == JsonValueKind.Object
            && trigger.Envelope.TryGetProperty(TriggerEnvelope.PayloadKey, out var payload) && payload.ValueKind == JsonValueKind.Object)
        {
            var untyped = payload.EnumerateObject().Cast<JsonProperty?>().FirstOrDefault(property => !terms.ContainsKey(property!.Value.Name));
            if (untyped is { } offender)
                throw new RunImageException(RunImageRules.TermUnresolvable, null, offender.Name,
                    $"The run image holds trigger payload '{offender.Name}' with no type. Discard the image and start the run again.");
        }

        var written = trigger.Envelope.ValueKind == JsonValueKind.Object
            && trigger.Envelope.TryGetProperty(TriggerEnvelope.PayloadKey, out var stored) && stored.ValueKind == JsonValueKind.Object
                ? stored.EnumerateObject().Select(property => property.Name).ToHashSet(StringComparer.Ordinal)
                : [];
        if (terms.Keys.FirstOrDefault(key => !written.Contains(key)) is { } unwritten)
            throw new RunImageException(RunImageRules.TermUnresolvable, null, unwritten,
                $"The run image spells a type for trigger payload '{unwritten}', which the stored trigger does not hold. Discard the image and start the run again.");

        try
        {
            return PersistedValueCodec.ReadTriggerEnvelope(trigger.Envelope.GetRawText(), name => terms.GetValueOrDefault(name));
        }
        catch (PersistedPayloadException ex)
        {
            throw new RunImageException(RunImageRules.ValueUnreadable, null, ex.Port,
                $"The trigger envelope of the run image does not read: {ex.Message}. Discard the image and start the run again.", ex);
        }
    }

    private static (Dictionary<string, JsonElement> Json, Dictionary<string, object?> Values) WriteAndRead(
        MachineValueSchema schema, IReadOnlyDictionary<string, object?> outputs, Func<string, Exception, RunImageException> refusal)
    {
        var json = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        var values = new Dictionary<string, object?>(StringComparer.Ordinal);
        foreach (var (port, value) in outputs)
        {
            if (!schema.Admits(port))
                continue;
            try
            {
                var types = schema.TypesFor([port]);
                var text = PersistedValueCodec.WriteAnswer(new Dictionary<string, object?> { [port] = value }, types);
                using var document = JsonDocument.Parse(text);
                values[port] = PersistedValueCodec.ReadAnswer(text, types, Path, null)[port];
                json[port] = document.RootElement.GetProperty(port).Clone();
            }
            catch (Exception ex) when (ex is not (OperationCanceledException or OutOfMemoryException))
            {
                throw refusal(port, ex);
            }
        }

        return (json, values);
    }

    internal static Dictionary<string, object?> ReadOutputs(
        MachineValueSchema schema, IReadOnlyDictionary<string, JsonElement> stored, MachineNodePath? at)
    {
        var buffer = new System.Buffers.ArrayBufferWriter<byte>();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            foreach (var (port, value) in stored)
            {
                writer.WritePropertyName(port);
                value.WriteTo(writer);
            }

            writer.WriteEndObject();
        }

        try
        {
            var text = System.Text.Encoding.UTF8.GetString(buffer.WrittenSpan);
            return new Dictionary<string, object?>(PersistedValueCodec.ReadAnswer(text, schema.TypesFor(stored.Keys), Path, null), StringComparer.Ordinal);
        }
        catch (PersistedPayloadException ex)
        {
            throw new RunImageException(RunImageRules.ValueUnreadable, at, ex.Port,
                $"A value of the run image does not read as its port type: {ex.Message}. Discard the image and start the run again.", ex);
        }
    }

    internal static void CheckKnown(RunImage image, MachineProgram program)
    {
        foreach (var byNode in image.LiveValues.GroupBy(value => value.Node.ToMachine()))
            CheckKnown(program, byNode.Key, byNode);
    }

    private static MachineValueSchema CheckKnown(MachineProgram program, MachineNodePath node, IEnumerable<RunImageLiveValue> values)
    {
        var schema = program.SchemaOf(node)
            ?? throw new RunImageException(RunImageRules.LiveValueUnknown, node, null,
                $"The run image holds a value of node '{node}', which the program does not write. Discard the image and start the run again.");
        if (values.FirstOrDefault(value => !schema.Admits(value.Output)) is { } unknown)
            throw new RunImageException(RunImageRules.LiveValueUnknown, node, unknown.Output,
                $"The run image holds output '{unknown.Output}' of node '{node}', which the node does not write. Discard the image and start the run again.");
        if (values.GroupBy(value => value.Output, StringComparer.Ordinal).FirstOrDefault(group => group.Count() > 1) is { } repeated)
            throw new RunImageException(RunImageRules.FormatUnknown,
                $"The run image holds output '{repeated.Key}' of node '{node}' twice. Discard the image and start the run again.");
        return schema;
    }

    internal static IReadOnlyDictionary<string, object?> ReadNode(RunImage image, MachineProgram program, MachineNodePath node)
    {
        var schema = program.SchemaOf(node) ?? throw new RunImageException(RunImageRules.LiveValueUnknown, node, null, $"The program writes no value at '{node}'.");
        return ReadOutputs(schema, image.LiveValues.Where(value => value.Node.ToMachine() == node).ToDictionary(value => value.Output, value => value.Value), node);
    }

    internal static Dictionary<string, IReadOnlyDictionary<string, object?>> ReadCanvas(RunImage image, MachineProgram program, MachineNodePath? container, string? branch)
    {
        var result = new Dictionary<string, IReadOnlyDictionary<string, object?>>(StringComparer.Ordinal);
        foreach (var group in image.LiveValues.GroupBy(value => value.Node.ToMachine()))
        {
            var segments = group.Key.Segments;
            var prefix = container?.Segments.Count ?? 0;
            if (segments.Count != prefix + 1 || segments[^1].Branch != branch || (container is not null && !group.Key.IsInBodyOf(container)))
                continue;
            if (group.Key.NodeId == MachineNodePath.InputsId)
                continue;
            result[group.Key.NodeId] = ReadNode(image, program, group.Key);
        }

        return result;
    }

    private static string Reason(Exception ex) => ex.Message.TrimEnd('.') + ".";
}
