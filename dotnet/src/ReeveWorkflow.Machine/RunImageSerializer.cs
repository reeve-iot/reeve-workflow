using System.Diagnostics.CodeAnalysis;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace ReeveWorkflow.Machine;

/// <summary>A run image as UTF-8 JSON, with its size.</summary>
[Experimental("RWMACHINE001")]
public sealed record SerializedRunImage(byte[] Utf8Json)
{
    /// <summary>The size of the JSON in bytes. The machine caps nothing; a driver that caps images reads this.</summary>
    public int SizeInBytes => Utf8Json.Length;
}

/// <summary>Writes a <see cref="RunImage"/> as JSON that is the same for the same image in every process, and reads it back.</summary>
[Experimental("RWMACHINE001")]
public static class RunImageSerializer
{
    private const int MaxDepth = 128;

    private static readonly JsonSerializerOptions Options = new()
    {
        MaxDepth = MaxDepth,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        RespectNullableAnnotations = true,
        RespectRequiredConstructorParameters = true,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        AllowDuplicateProperties = false,
    };

    private static readonly RunImageJsonContext Context = new(Options);

    /// <summary>Writes <paramref name="image"/> with its format tag first. Members with no order of their own (the parameters, the
    /// live values, the skipped nodes, the leaf states and every dictionary) are written in ordinal order.</summary>
    /// <exception cref="RunImageException">The image is not in this format (<see cref="RunImageRules.FormatUnknown"/>).</exception>
    /// <exception cref="RunImageException">The image names a live value, a skipped node, a leaf state or a pinned version twice
    /// (<see cref="RunImageRules.EntryRepeated"/>), holds a null entry or a malformed node path.</exception>
    public static SerializedRunImage Serialize(RunImage image)
    {
        ArgumentNullException.ThrowIfNull(image);
        if (!string.Equals(image.Format, RunImage.FormatTag, StringComparison.Ordinal))
            throw new RunImageException(RunImageRules.FormatUnknown,
                $"The run image is tagged '{image.Format}', and this library writes only '{RunImage.FormatTag}'.");
        Validate(image);
        return new SerializedRunImage(JsonSerializer.SerializeToUtf8Bytes(Normalised(image), Context.RunImage));
    }

    /// <summary>Reads an image from UTF-8 JSON.</summary>
    /// <exception cref="RunImageException">The bytes are not JSON, the format tag is missing or unknown, or the image does not read
    /// (<see cref="RunImageRules.FormatUnknown"/>), or it names an entry twice (<see cref="RunImageRules.EntryRepeated"/>).</exception>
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
        if (!string.Equals(tag, RunImage.FormatTag, StringComparison.Ordinal))
            throw new RunImageException(RunImageRules.FormatUnknown,
                tag is null
                    ? $"The run image carries no format tag. This library reads '{RunImage.FormatTag}'; discard the image, or read it with the release that wrote it."
                    : $"The run image is tagged '{tag}', and this library reads only '{RunImage.FormatTag}'. Read it with the release that wrote it, or discard it.");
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
        if (image.Parameters is null || image.Pending is null || image.Clock is null)
            Malformed("a member that must be present is null");
        if (image.Trigger is { } trigger && (trigger.Terms is null || trigger.Envelope.ValueKind != JsonValueKind.Object))
            Malformed("the trigger holds no envelope object or no terms");
        Entries(image.PinnedVersions, "pinned version");
        Entries(image.Frames, "frame");
        Entries(image.Handlers, "handler");
        Entries(image.LiveValues, "live value");
        Entries(image.Skipped, "skipped node");
        Entries(image.LeafStates, "leaf state");
        Entries(image.Noted, "noted line");
        foreach (var handler in image.Handlers)
        {
            if (handler.Node is null || handler.CatchResult is RunImageCatchFailed { Error: null })
                Malformed("a handler holds no node or an empty catch error");
        }

        foreach (var frame in image.Frames.OfType<RunImageLoopFrame>())
        {
            if (frame.Collected is null || frame.Collected.Values.Any(list => list is null))
                Malformed("a loop frame holds null collected outputs");
        }

        var nodes = image.Frames.Select(frame => frame.Node).Concat(image.Handlers.Select(handler => handler.Node))
            .Concat(image.LiveValues.Select(value => value.Node)).Concat(image.Skipped)
            .Concat(image.LeafStates.Select(state => state.Node));
        if (image.Pending is RunImageStarted started)
            nodes = nodes.Append(started.Node);
        if (image.Pending is RunImageWaiting waiting)
        {
            if (waiting.Node is null || waiting.Spec is null || waiting.ObservedJson is null)
                Malformed("a wait holds no node, no spec or no observed inputs");
            if (RunImageWaitRules.CheckWaiting(waiting) is { } problem)
                Malformed(problem);
            nodes = nodes.Append(waiting.Node);
        }

        if (image.Restart is { } restart)
        {
            if (image.Run is null || image.Run.MaxAttempts <= 1)
                Malformed("a restart point exists in a run that has no run retry");
            if (image.Clock.SegmentFirstAttempt < 1 || image.Clock.SegmentFirstAttempt > image.Clock.Attempt)
                Malformed("the segment's first attempt is outside the run's attempts");
            Entries(restart.Frames, "restart frame");
            Entries(restart.Handlers, "restart handler");
            Entries(restart.LiveValues, "restart live value");
            Entries(restart.Skipped, "restart skipped node");
            nodes = nodes.Concat(restart.Frames.Select(frame => frame.Node)).Concat(restart.Handlers.Select(handler => handler.Node))
                .Concat(restart.LiveValues.Select(value => value.Node)).Concat(restart.Skipped);
        }
        foreach (var node in nodes)
        {
            if (node is null || node.Segments is null || node.Segments.Any(segment => segment is null))
                Malformed("a node path is null or holds a null segment");
            node!.ToMachine();
        }

        Unique(image.PinnedVersions, version => version, "pinned version");
        Unique(image.LiveValues, value => value.Key, "live value");
        Unique(image.Skipped, node => node.ToMachine(), "skipped node");
        Unique(image.LeafStates, state => state.Node.ToMachine(), "leaf state");
        Unique(image.Noted, line => line, "noted line");
        Unique(image.Handlers, handler => handler.Node.ToMachine(), "handler");
        Unique(image.Frames, frame => (frame.GetType(), frame.Node.ToMachine()), "frame");
    }

    private static void Entries<T>(IEnumerable<T>? entries, string what)
    {
        if (entries is null || entries.Any(entry => entry is null))
            Malformed($"the {what} list is null or holds a null entry");
    }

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
        Pending = image.Pending is RunImageWaiting waiting ? waiting with { Spec = SortedKeys(waiting.Spec) } : image.Pending,
        Restart = image.Restart is { } restart
            ? restart with { Frames = [.. restart.Frames.Select(NormalisedFrame)], LiveValues = [.. restart.LiveValues.OrderBy(value => value.Key)], Skipped = [.. restart.Skipped.OrderBy(node => node.ToMachine())] }
            : null,
        Noted = [.. image.Noted.Order(StringComparer.Ordinal)],
    };

    private static RunImageWaitSpec SortedKeys(RunImageWaitSpec spec) => spec switch
    {
        RunImageWaitTrigger trigger => trigger with { Keys = [.. trigger.Keys.Order(StringComparer.Ordinal)] },
        RunImageWaitRecheck recheck => recheck with { Keys = [.. recheck.Keys.Order(StringComparer.Ordinal)] },
        _ => spec,
    };

    private static RunImageFrame NormalisedFrame(RunImageFrame frame) => frame is RunImageLoopFrame loop
        ? loop with { Collected = new SortedDictionary<string, IReadOnlyList<JsonElement>>(loop.Collected.ToDictionary(), StringComparer.Ordinal) }
        : frame;

    private static IReadOnlyDictionary<string, JsonElement> Ordered(IReadOnlyDictionary<string, JsonElement> values) =>
        new SortedDictionary<string, JsonElement>(values.ToDictionary(), StringComparer.Ordinal);
}
