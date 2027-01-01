using System.Buffers;
using System.Diagnostics.CodeAnalysis;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace ReeveWorkflow.Machine;

/// <summary>A run image as UTF-8 JSON, with its size.</summary>
public sealed record SerializedRunImage(byte[] Utf8Json)
{
    /// <summary>The size of the JSON in bytes. The machine caps nothing; a driver that caps images reads this.</summary>
    public int SizeInBytes => Utf8Json.Length;
}

/// <summary>Writes a <see cref="RunImage"/> as JSON that is the same for the same image in every process, and reads it back.</summary>
public static class RunImageSerializer
{
    private const int MaxDepth = 128;

    private const string FirstFormatTag = "reeve.run-image/1";

    private static readonly JsonSerializerOptions Options = new()
    {
        MaxDepth = MaxDepth,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        RespectNullableAnnotations = true,
        RespectRequiredConstructorParameters = true,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        AllowDuplicateProperties = false,
    };

    internal static RunImageJsonContext Context { get; } = new(Options);

    /// <summary>Writes <paramref name="image"/> with its format tag first. Members with no order of their own (the parameters, the
    /// live values, the skipped nodes, the leaf states and every dictionary) are written in ordinal order.</summary>
    /// <exception cref="RunImageException">The image is not in this format (<see cref="RunImageRules.FormatUnknown"/>).</exception>
    /// <exception cref="RunImageException">The image names a live value, a skipped node, a leaf state or a pinned version twice
    /// (<see cref="RunImageRules.EntryRepeated"/>), holds a null entry or a malformed node path.</exception>
    /// <exception cref="RunImageException">The trigger envelope does not read (<see cref="RunImageRules.ValueUnreadable"/>).</exception>
    public static SerializedRunImage Serialize(RunImage image)
    {
        ArgumentNullException.ThrowIfNull(image);
        if (!string.Equals(image.Format, RunImage.FormatTag, StringComparison.Ordinal))
            throw new RunImageException(RunImageRules.FormatUnknown,
                $"The run image is tagged '{image.Format}', and this library writes only '{RunImage.FormatTag}'.");
        Validate(image);
        return new SerializedRunImage(JsonSerializer.SerializeToUtf8Bytes(Normalised(image), Context.RunImage));
    }

    /// <summary>Reads an image from UTF-8 JSON. An image tagged <c>reeve.run-image/1</c> is read without the next check its pending wait holds, and the
    /// image answered is tagged <see cref="RunImage.FormatTag"/>, so it is written in the current format.</summary>
    /// <exception cref="RunImageException">The bytes are not JSON, the format tag is missing or unknown, or the image does not read
    /// (<see cref="RunImageRules.FormatUnknown"/>), or it names an entry twice (<see cref="RunImageRules.EntryRepeated"/>).</exception>
    /// <exception cref="RunImageException">The trigger envelope does not read (<see cref="RunImageRules.ValueUnreadable"/>).</exception>
    public static RunImage Deserialize(ReadOnlySpan<byte> utf8Json)
    {
        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(utf8Json.ToArray(), new JsonDocumentOptions { MaxDepth = MaxDepth });
        }
        catch (JsonException ex)
        {
            throw new RunImageException(RunImageRules.FormatUnknown,
                "The run image is not JSON. It was cut short or is not a run image; discard it and start the run again.", ex);
        }

        using (document)
            return Read(document.RootElement);
    }

    /// <summary>Reads an image from JSON text.</summary>
    /// <exception cref="RunImageException">See <see cref="Deserialize(ReadOnlySpan{byte})"/>.</exception>
    public static RunImage Deserialize(string json)
    {
        ArgumentNullException.ThrowIfNull(json);
        return Deserialize(System.Text.Encoding.UTF8.GetBytes(json));
    }

    private static RunImage Read(JsonElement root)
    {
        var tag = root.ValueKind == JsonValueKind.Object && root.TryGetProperty("format", out var format) && format.ValueKind == JsonValueKind.String
            ? format.GetString()
            : null;
        return tag switch
        {
            RunImage.FormatTag => ReadCurrent(root),
            FirstFormatTag => ReadFirstFormat(root),
            null => throw new RunImageException(RunImageRules.FormatUnknown,
                $"The run image carries no format tag. This library reads '{RunImage.FormatTag}' and '{FirstFormatTag}'; discard the image, or read it with the release that wrote it."),
            _ => throw new RunImageException(RunImageRules.FormatUnknown,
                $"The run image is tagged '{tag}', and this library reads only '{RunImage.FormatTag}' and '{FirstFormatTag}'. Read it with the release that wrote it, or discard it."),
        };
    }

    private static RunImage ReadFirstFormat(JsonElement root)
    {
        var current = new ArrayBufferWriter<byte>();
        using (var writer = new Utf8JsonWriter(current))
        {
            writer.WriteStartObject();
            foreach (var member in root.EnumerateObject())
            {
                writer.WritePropertyName(member.Name);
                switch (member.Name)
                {
                    case "format":
                        writer.WriteStringValue(RunImage.FormatTag);
                        break;
                    case "pending" when IsWaiting(member.Value):
                        WriteWithoutNextCheck(writer, member.Value);
                        break;
                    default:
                        writer.WriteRawValue(member.Value.GetRawText());
                        break;
                }
            }

            writer.WriteEndObject();
        }

        using var upgraded = JsonDocument.Parse(current.WrittenMemory, new JsonDocumentOptions { MaxDepth = MaxDepth });
        return ReadCurrent(upgraded.RootElement);
    }

    private static bool IsWaiting(JsonElement pending) =>
        pending.ValueKind == JsonValueKind.Object && pending.TryGetProperty("kind", out var kind)
        && kind.ValueKind == JsonValueKind.String && kind.ValueEquals("waiting");

    private static void WriteWithoutNextCheck(Utf8JsonWriter writer, JsonElement waiting)
    {
        writer.WriteStartObject();
        foreach (var member in waiting.EnumerateObject().Where(member => !member.NameEquals("nextCheck")))
        {
            writer.WritePropertyName(member.Name);
            writer.WriteRawValue(member.Value.GetRawText());
        }

        writer.WriteEndObject();
    }

    private static RunImage ReadCurrent(JsonElement root)
    {
        try
        {
            var image = JsonSerializer.Deserialize(root, Context.RunImage)
                ?? throw new RunImageException(RunImageRules.FormatUnknown, "The run image is empty. Discard it and start the run again.");
            Validate(image);
            return image;
        }
        catch (Exception ex) when (ex is JsonException or NotSupportedException or InvalidOperationException or ArgumentException)
        {
            throw new RunImageException(RunImageRules.FormatUnknown,
                $"The run image does not read as '{RunImage.FormatTag}': {ex.Message} Discard it and start the run again.", ex);
        }
    }

    private static void Validate(RunImage image)
    {
        if (image.Parameters is null || image.Pending is null || image.Clock is null || image.StartChain is null)
            Malformed("a member that must be present is null");
        if (image.Trigger is { } trigger && (trigger.Terms is null || trigger.Envelope.ValueKind != JsonValueKind.Object))
            Malformed("the trigger holds no envelope object or no terms");
        RunImageValues.TriggerIdOf(image);
        Entries(image.PinnedVersions, "pinned version");
        Entries(image.LeafStates, "leaf state");
        Entries(image.Noted, "note");
        if (image.Noted.Any(note => note.NodeId is null || note.BlockTypeId is null))
            Malformed("a note holds no node id or no block type id");
        if (image.Clock.SegmentFirstAttempt < 1 || image.Clock.SegmentFirstAttempt > image.Clock.Attempt)
            Malformed("the segment's first attempt is outside the run's attempts");
        var held = new List<Held> { new(image.Frames, image.Handlers, image.LiveValues, image.Skipped, string.Empty) };
        if (image.Restart is { } restart)
        {
            if (image.Run is null || image.Run.MaxAttempts <= 1)
                Malformed("a restart point exists in a run that has no run retry");
            held.Add(new(restart.Frames, restart.Handlers, restart.LiveValues, restart.Skipped, "restart "));
            if (restart.Fault is { } fault)
            {
                if (string.IsNullOrWhiteSpace(fault.Code) || fault.Message is null || string.IsNullOrWhiteSpace(fault.ExceptionType))
                    Malformed("a restart point's fault holds no code, message or exception type");
                if (RunImageWaitRules.ObjectJson(fault.ObservedJson, "the restart fault's observed inputs") is { } observed)
                    Malformed(observed);
            }
        }

        foreach (var list in held)
        {
            Entries(list.Frames, $"{list.Prefix}frame");
            Entries(list.Handlers, $"{list.Prefix}handler");
            Entries(list.LiveValues, $"{list.Prefix}live value");
            Entries(list.Skipped, $"{list.Prefix}skipped node");
            foreach (var handler in list.Handlers)
            {
                if (handler.Node is null || handler.CatchResult is RunImageCatchFailed { Error: null })
                    Malformed($"a {list.Prefix}handler holds no node or an empty catch error");
            }

            foreach (var frame in list.Frames.OfType<RunImageLoopFrame>())
            {
                if (frame.Collected is null || frame.Collected.Values.Any(values => values is null))
                    Malformed($"a {list.Prefix}loop frame holds null collected outputs");
            }
        }

        var nodes = held.SelectMany(list => list.Frames.Select(frame => frame.Node).Concat(list.Handlers.Select(handler => handler.Node))
                .Concat(list.LiveValues.Select(value => value.Node)).Concat(list.Skipped))
            .Concat(image.LeafStates.Select(state => state.Node));
        if (image.Pending is RunImageStarted started)
            nodes = nodes.Append(started.Node);
        if (image.Pending is RunImageRestarting restarting && (restarting.NotBefore == default || restarting.Failure?.Code is null || restarting.Failure.Message is null))
            Malformed("the run waits for its next attempt and holds no time it begins at or no failure of the attempt before it");
        if (image.Pending is RunImageWaiting waiting)
        {
            if (waiting.Node is null || waiting.Spec is null || waiting.ObservedJson is null)
                Malformed("a wait holds no node, no spec or no observed inputs");
            if (RunImageWaitRules.CheckWaiting(waiting) is { } problem)
                Malformed(problem);
            nodes = nodes.Append(waiting.Node);
        }

        foreach (var node in nodes)
        {
            if (node is null || node.Segments is null || node.Segments.Any(segment => segment is null))
                Malformed("a node path is null or holds a null segment");
            node!.ToMachine();
        }

        Unique(image.PinnedVersions, version => version, "pinned version");
        Unique(image.LeafStates, state => state.Node.ToMachine(), "leaf state");
        Unique(image.Noted, note => note, "note");
        foreach (var list in held)
        {
            Unique(list.LiveValues, value => value.Key, $"{list.Prefix}live value");
            Unique(list.Skipped, node => node.ToMachine(), $"{list.Prefix}skipped node");
            Unique(list.Handlers, handler => handler.Node.ToMachine(), $"{list.Prefix}handler");
            Unique(list.Frames, frame => (frame.GetType(), frame.Node.ToMachine()), $"{list.Prefix}frame");
        }
    }

    private sealed record Held(
        IReadOnlyList<RunImageFrame> Frames, IReadOnlyList<RunImageHandler> Handlers, IReadOnlyList<RunImageLiveValue> LiveValues,
        IReadOnlyList<RunImageNodePath> Skipped, string Prefix);

    private static void Entries<T>(IEnumerable<T>? entries, string what)
    {
        if (entries is null || entries.Any(entry => entry is null))
            Malformed($"the {what} list is null or holds a null entry");
    }

    [DoesNotReturn]
    private static void Malformed(string reason) =>
        throw new RunImageException(RunImageRules.FormatUnknown,
            $"The run image does not hold together: {reason}. Discard it and start the run again.");

    private static void Unique<T, TKey>(IEnumerable<T> entries, Func<T, TKey> key, string what)
        where TKey : notnull
    {
        var seen = new HashSet<TKey>();
        foreach (var entry in entries)
        {
            if (!seen.Add(key(entry)))
                throw new RunImageException(RunImageRules.EntryRepeated, $"The run image holds the {what} '{key(entry)}' twice. Discard the image and start the run again.");
        }
    }

    private static RunImage Normalised(RunImage image) => image with
    {
        PinnedVersions = [.. image.PinnedVersions.OrderBy(version => version.WorkflowId).ThenBy(version => version.VersionId)],
        Parameters = Ordered(image.Parameters),
        LiveValues = [.. image.LiveValues.OrderBy(value => value.Key)],
        Skipped = [.. image.Skipped.OrderBy(node => node.ToMachine())],
        LeafStates = [.. image.LeafStates.OrderBy(state => state.Node.ToMachine())],
        Frames = [.. image.Frames.Select(NormalisedFrame)],
        Restart = image.Restart is { } restart
            ? restart with { Frames = [.. restart.Frames.Select(NormalisedFrame)], LiveValues = [.. restart.LiveValues.OrderBy(value => value.Key)], Skipped = [.. restart.Skipped.OrderBy(node => node.ToMachine())] }
            : null,
        Noted = [.. image.Noted
            .OrderBy(note => note.Callee?.ToString("N") ?? string.Empty, StringComparer.Ordinal).ThenBy(note => note.NodeId, StringComparer.Ordinal)
            .ThenBy(note => note.Rule).ThenBy(note => note.BlockTypeId, StringComparer.Ordinal).ThenBy(note => note.Count)],
    };

    private static RunImageFrame NormalisedFrame(RunImageFrame frame) => frame is RunImageLoopFrame loop
        ? loop with { Collected = new SortedDictionary<string, IReadOnlyList<JsonElement>>(loop.Collected.ToDictionary(), StringComparer.Ordinal) }
        : frame;

    private static IReadOnlyDictionary<string, JsonElement> Ordered(IReadOnlyDictionary<string, JsonElement> values) =>
        new SortedDictionary<string, JsonElement>(values.ToDictionary(), StringComparer.Ordinal);
}
