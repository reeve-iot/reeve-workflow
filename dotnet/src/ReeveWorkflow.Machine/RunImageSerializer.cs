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
    };

    private static readonly RunImageJsonContext Context = new(Options);

    /// <summary>Writes <paramref name="image"/> with its format tag first. Members with no order of their own (the parameters, the
    /// live values, the skipped nodes, the leaf states and every dictionary) are written in ordinal order.</summary>
    /// <exception cref="RunImageException">The image is not in this format (<see cref="RunImageRules.FormatUnknown"/>).</exception>
    /// <exception cref="ArgumentException">The image names a live value, a skipped node or a leaf state twice.</exception>
    public static SerializedRunImage Serialize(RunImage image)
    {
        ArgumentNullException.ThrowIfNull(image);
        if (!string.Equals(image.Format, RunImage.FormatTag, StringComparison.Ordinal))
            throw new RunImageException(RunImageRules.FormatUnknown,
                $"The run image is tagged '{image.Format}', and this library writes only '{RunImage.FormatTag}'.");
        return new SerializedRunImage(JsonSerializer.SerializeToUtf8Bytes(Normalised(image), Context.RunImage));
    }

    /// <summary>Reads an image from UTF-8 JSON.</summary>
    /// <exception cref="RunImageException">The bytes are not JSON, the format tag is missing or unknown, or the image does not read
    /// (<see cref="RunImageRules.FormatUnknown"/>).</exception>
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
            return JsonSerializer.Deserialize(root, Context.RunImage)
                ?? throw new RunImageException(RunImageRules.FormatUnknown, "The run image is empty. Discard it and start the run again.");
        }
        catch (Exception ex) when (ex is JsonException or NotSupportedException or InvalidOperationException or ArgumentException)
        {
            throw new RunImageException(RunImageRules.FormatUnknown,
                $"The run image does not read as '{RunImage.FormatTag}': {ex.Message} Discard it and start the run again.", ex);
        }
    }

    private static RunImage Normalised(RunImage image)
    {
        foreach (var node in image.Frames.Select(frame => frame.Node).Concat(image.Handlers.Select(handler => handler.Node))
                     .Concat(image.Pending is RunImageStarted started ? [started.Node] : []))
            node.ToMachine();
        return image with
        {
            Parameters = Ordered(image.Parameters),
            LiveValues = Distinct([.. image.LiveValues.Select(value => (Item: value, Key: value.Key)).OrderBy(pair => pair.Key)], "live value"),
            Skipped = Distinct([.. image.Skipped.Select(node => (Item: node, Key: node.ToMachine())).OrderBy(pair => pair.Key)], "skipped node"),
            LeafStates = Distinct([.. image.LeafStates.Select(state => (Item: state, Key: state.Node.ToMachine())).OrderBy(pair => pair.Key)], "leaf state"),
            Frames = [.. image.Frames.Select(NormalisedFrame)],
        };
    }

    private static RunImageFrame NormalisedFrame(RunImageFrame frame) => frame is RunImageLoopFrame loop
        ? loop with { Accumulators = Ordered(loop.Accumulators), IterationOutputs = [.. loop.IterationOutputs.Select(Ordered)] }
        : frame;

    private static IReadOnlyDictionary<string, JsonElement> Ordered(IReadOnlyDictionary<string, JsonElement> values) =>
        new SortedDictionary<string, JsonElement>(values.ToDictionary(), StringComparer.Ordinal);

    private static List<T> Distinct<T, TKey>(List<(T Item, TKey Key)> ordered, string what)
        where TKey : IEquatable<TKey>
    {
        for (var index = 1; index < ordered.Count; index++)
        {
            if (ordered[index].Key.Equals(ordered[index - 1].Key))
                throw new ArgumentException($"The run image holds the {what} '{ordered[index].Key}' twice.");
        }

        return [.. ordered.Select(pair => pair.Item)];
    }
}
