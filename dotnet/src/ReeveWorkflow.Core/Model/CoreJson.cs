using System.Collections;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using ReeveWorkflow.Abstractions;
using ReeveWorkflow.Core.Compilation;
using ReeveWorkflow.Core.Execution;

namespace ReeveWorkflow.Core.Model;

[JsonSourceGenerationOptions(PropertyNameCaseInsensitive = true, UseStringEnumConverter = true)]
[JsonSerializable(typeof(object))]
[JsonSerializable(typeof(string))]
[JsonSerializable(typeof(Guid))]
[JsonSerializable(typeof(DateTimeOffset))]
[JsonSerializable(typeof(JsonElement))]
[JsonSerializable(typeof(Dictionary<string, object?>))]
[JsonSerializable(typeof(IReadOnlyDictionary<string, object?>))]
[JsonSerializable(typeof(List<object?>))]
[JsonSerializable(typeof(Dictionary<Guid, Guid>))]
[JsonSerializable(typeof(IReadOnlyDictionary<Guid, Guid>))]
[JsonSerializable(typeof(WorkflowDefinition))]
[JsonSerializable(typeof(WorkflowRetryPolicy))]
[JsonSerializable(typeof(WorkflowCheckpointPolicy))]
[JsonSerializable(typeof(WorkflowSuspensionStatePayload))]
[JsonSerializable(typeof(List<WorkflowContinuationFrame>))]
[JsonSerializable(typeof(IReadOnlyList<WorkflowContinuationFrame>))]
[JsonSerializable(typeof(WorkflowWaitTemplateConfig))]
[JsonSerializable(typeof(WorkflowStoredTemplateConfig))]
[JsonSerializable(typeof(WorkflowPredicateWaitConfig))]
[JsonSerializable(typeof(WorkflowWaitForTriggerConfig))]
[JsonSerializable(typeof(WorkflowSleepConfig))]
[JsonSerializable(typeof(WorkflowSubRunOutcomes.Wait))]
[JsonSerializable(typeof(WorkflowSubRunOutcomes.Outcome))]
[JsonSerializable(typeof(WorkflowWakeDropNote))]
[JsonSerializable(typeof(WorkflowNodeErrorNote))]
[JsonSerializable(typeof(IReadOnlyList<string>))]
[JsonSerializable(typeof(IReadOnlyList<CompilationDiagnostic>))]
internal sealed partial class CoreJsonContext : JsonSerializerContext;

[JsonSourceGenerationOptions(JsonSerializerDefaults.Web)]
[JsonSerializable(typeof(WorkflowFindingLogData))]
[JsonSerializable(typeof(WorkflowDiagnosticLogData))]
internal sealed partial class CoreWebJsonContext : JsonSerializerContext;

[JsonSerializable(typeof(WorkflowDefinition))]
internal sealed partial class StoredDocumentJsonContext : JsonSerializerContext;

internal static class CoreJson
{
    private const string FallbackGuard =
        "Reached only when JsonSerializer.IsReflectionEnabledByDefault holds, which trimmed and NativeAOT publishes turn off by default.";

    private static readonly ConditionalWeakTable<JsonSerializerOptions, JsonSerializerOptions> Derived = new();

    internal static JsonSerializerOptions Options { get; } = Build(new JsonSerializerOptions { PropertyNameCaseInsensitive = true }, CoreJsonContext.Default, enumNames: true);

    internal static JsonSerializerOptions Plain { get; } = Build(new JsonSerializerOptions(), AbstractionsJsonContext.Default, enumNames: false);

    internal static JsonSerializerOptions Relaxed { get; } =
        Build(new JsonSerializerOptions { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping }, AbstractionsJsonContext.Default, enumNames: false);

    internal static JsonTypeInfo<object?> Any { get; } = Info<object?>();

    internal static JsonTypeInfo<object?> PlainAny { get; } = (JsonTypeInfo<object?>)Plain.GetTypeInfo(typeof(object));

    internal static JsonTypeInfo<object?> PlainAnyWith(JsonSerializerOptions options) =>
        (JsonTypeInfo<object?>)Build(options, AbstractionsJsonContext.Default, enumNames: false).GetTypeInfo(typeof(object));

    internal static JsonTypeInfo<T> Info<T>() => (JsonTypeInfo<T>)Options.GetTypeInfo(typeof(T));

    internal static JsonTypeInfo<T> Info<T>(JsonSerializerOptions requested) =>
        (JsonTypeInfo<T>)(ReferenceEquals(requested, WorkflowGraphHelpers.JsonOptions) ? Options : Derived.GetValue(requested, Derive))
            .GetTypeInfo(typeof(T));

    internal static JsonTypeInfo<T> Refusing<T>(JsonSerializerOptions requested) =>
        (JsonTypeInfo<T>)JsonMembers.Refusing(ReferenceEquals(requested, WorkflowGraphHelpers.JsonOptions) ? Options : Derived.GetValue(requested, Derive))
            .GetTypeInfo(typeof(T));

    internal static JsonTypeInfo<T> Web<T>() => (JsonTypeInfo<T>)CoreWebJsonContext.Default.GetTypeInfo(typeof(T))!;

    internal static JsonSerializerOptions Attach(JsonSerializerOptions options, IJsonTypeInfoResolver resolver)
    {
        options.TypeInfoResolverChain.Add(resolver);
        AddFallback(options, enumNames: false);
        options.MakeReadOnly();
        return options;
    }

    private static JsonSerializerOptions Build(JsonSerializerOptions options, IJsonTypeInfoResolver resolver, bool enumNames)
    {
        options.Converters.Add(new PortValueJsonConverter());
        options.TypeInfoResolverChain.Add(resolver);
        AddFallback(options, enumNames);
        options.MakeReadOnly();
        return options;
    }

    private static JsonSerializerOptions Derive(JsonSerializerOptions requested)
    {
        var derived = new JsonSerializerOptions(requested) { TypeInfoResolver = null };
        derived.Converters.Add(new PortValueJsonConverter());
        derived.TypeInfoResolverChain.Add(CoreJsonContext.Default);
        if (requested.TypeInfoResolver is { } own)
            derived.TypeInfoResolverChain.Add(own);
        else
            AddFallback(derived, enumNames: false);
        derived.MakeReadOnly();
        return derived;
    }

    [UnconditionalSuppressMessage("Trimming", "IL2026", Justification = FallbackGuard)]
    [UnconditionalSuppressMessage("AOT", "IL3050", Justification = FallbackGuard)]
    private static void AddFallback(JsonSerializerOptions options, bool enumNames)
    {
        if (!JsonSerializer.IsReflectionEnabledByDefault)
            return;
        if (enumNames)
            options.Converters.Add(new JsonStringEnumConverter());
        options.TypeInfoResolverChain.Add(new DefaultJsonTypeInfoResolver());
    }
}

internal sealed class PortValueJsonConverter : JsonConverter<object>
{
    public override object? Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) =>
        options.UnknownTypeHandling == JsonUnknownTypeHandling.JsonNode
            ? JsonMetadataServices.JsonNodeConverter.Read(ref reader, typeof(JsonNode), options)
            : JsonMetadataServices.JsonElementConverter.Read(ref reader, typeof(JsonElement), options);

    public override void Write(Utf8JsonWriter writer, object value, JsonSerializerOptions options)
    {
        var type = value.GetType();
        if (type == typeof(object))
        {
            writer.WriteStartObject();
            writer.WriteEndObject();
            return;
        }

        if (options.TryGetTypeInfo(type, out var info) || HostJsonTypes.TryGet(type, out info))
        {
            JsonSerializer.Serialize(writer, value, info);
            return;
        }

        if (WriteScalar(writer, value))
            return;
        var any = options.GetTypeInfo(typeof(object));
        if (PortMaps.TryEntries(value, out var entries))
        {
            writer.WriteStartObject();
            foreach (var (key, member) in entries)
            {
                writer.WritePropertyName(options.DictionaryKeyPolicy?.ConvertName(key) ?? key);
                JsonSerializer.Serialize(writer, member, any);
            }

            writer.WriteEndObject();
            return;
        }

        if (value is IEnumerable items)
        {
            writer.WriteStartArray();
            foreach (var item in items)
                JsonSerializer.Serialize(writer, item, any);
            writer.WriteEndArray();
            return;
        }

        throw new NotSupportedException(
            $"A {type.Name} cannot be written as JSON here: no JSON metadata is known for it. Register the type with a JsonTypeInfo, "
            + "or hand the value over as one of the library's types.");
    }

    private static bool WriteScalar(Utf8JsonWriter writer, object value)
    {
        switch (value)
        {
            case string text: writer.WriteStringValue(text); return true;
            case bool flag: writer.WriteBooleanValue(flag); return true;
            case long whole: writer.WriteNumberValue(whole); return true;
            case int whole: writer.WriteNumberValue(whole); return true;
            case short whole: writer.WriteNumberValue(whole); return true;
            case byte whole: writer.WriteNumberValue(whole); return true;
            case sbyte whole: writer.WriteNumberValue(whole); return true;
            case ushort whole: writer.WriteNumberValue(whole); return true;
            case uint whole: writer.WriteNumberValue(whole); return true;
            case ulong whole: writer.WriteNumberValue(whole); return true;
            case double number: writer.WriteNumberValue(number); return true;
            case float number: writer.WriteNumberValue(number); return true;
            case decimal number: writer.WriteNumberValue(number); return true;
            case DateTimeOffset instant: writer.WriteStringValue(instant); return true;
            case DateTime instant: writer.WriteStringValue(instant); return true;
            case Guid id: writer.WriteStringValue(id); return true;
            case JsonElement element: element.WriteTo(writer); return true;
            default: return false;
        }
    }
}

internal sealed record WorkflowWakeDropNote(Guid? SuspensionId, string Reason, string? Cause);

internal sealed record WorkflowNodeErrorNote(
    [property: JsonPropertyName("type")] string Type,
    [property: JsonPropertyName("message")] string Message,
    [property: JsonPropertyName("blockTypeId")] string BlockTypeId,
    [property: JsonPropertyName("nodeId")] string NodeId,
    [property: JsonPropertyName("caughtBy")] string? CaughtBy,
    [property: JsonPropertyName("policy")] string Policy,
    [property: JsonPropertyName("timestampUtc")] DateTimeOffset TimestampUtc);

internal sealed record WorkflowFindingLogData(
    string RuleId, string? NodeId, string? PortName, string? Parameter, IReadOnlyList<CanvasPathSegment> CanvasPath,
    Guid WorkflowId, Guid WorkflowVersionId);

internal sealed record WorkflowDiagnosticLogData(
    string RuleId, string? NodeId, string? PortName, IReadOnlyList<CanvasPathSegment> CanvasPath, string? BlockSource,
    Guid WorkflowId, Guid WorkflowVersionId);
