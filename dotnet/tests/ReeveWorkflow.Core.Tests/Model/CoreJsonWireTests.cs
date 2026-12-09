using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using AwesomeAssertions;
using ReeveWorkflow.Abstractions;
using ReeveWorkflow.Core.Compilation;
using ReeveWorkflow.Core.Execution;
using ReeveWorkflow.Core.Model;
using Xunit;

namespace ReeveWorkflow.Core.Tests.Model;

public sealed class CoreJsonWireTests
{
    private const string Definition = """
        {
          "nodes": [
            { "id": "in", "blockTypeId": "WorkflowInput", "position": { "x": 12.5, "y": -7.25 }, "configuration": { "Seed": 41 } },
            {
              "id": "branch", "blockTypeId": "IfElse", "position": { "x": 120, "y": 0 },
              "configuration": { "Condition": "${parameter.on}" }, "typeArguments": { "T": "Int" }, "passthrough": ["RoomId"],
              "errorPolicy": { "policy": "ContinueWithDefault", "defaultOutputJson": "{\"v\":1}", "routeToErrorPort": true },
              "outputPorts": [ { "name": "setpoint", "displayName": "Setpoint", "type": "Number", "sources": { "then": "Out" } } ],
              "subCanvases": {
                "then": {
                  "nodes": [ { "id": "sub-in", "blockTypeId": "WorkflowInput", "position": { "x": 0, "y": 0 }, "configuration": {} } ],
                  "edges": []
                }
              }
            }
          ],
          "edges": [ { "id": "e1", "sourceNodeId": "in", "targetNodeId": "branch", "mappings": { "Value": { "sourceOutputName": "Out" } } } ],
          "outputMappings": [ { "sourceNodeId": "branch", "sourceOutput": "setpoint", "workflowOutput": "Result" } ]
        }
        """;

    public static TheoryData<Type, string> EngineDocuments() => new()
    {
        { typeof(WorkflowDefinition), Definition },
        { typeof(WorkflowRetryPolicy), """{"maxAttempts":3,"backoffStrategy":"exponential","initialDelayMs":250}""" },
        { typeof(WorkflowCheckpointPolicy), """{"mode":"EveryBlock","heartbeatSeconds":30}""" },
        {
            typeof(WorkflowSuspensionStatePayload),
            """
            {"VariablesJson":"{\"a\":1}","PreviousOutputsJson":"{}","TriggerEnvelopeJson":"{\"é\":\"<>\"}",
             "ExecutionStateId":"0d6c1f3e-9a51-4b8e-8f43-2a1c5d7e9b10","PinnedVersionsJson":null,"InputNodeId":"in","CallDepth":2,
             "JournalExecutionId":null,"CheckpointFormat":"v2","NodeInFlight":"branch"}
            """
        },
        {
            typeof(List<WorkflowContinuationFrame>),
            """
            [{"SubCanvas":"then","PreviousOutputsJson":"{}","NodeInFlight":"n1",
              "CompletedBySubCanvas":{"then":[{"OutputsJson":"{\"x\":1}","Error":{"Message":"m","ExceptionType":"E","NodeId":"n","BlockTypeId":null,"Code":"c","Category":null}}]}}]
            """
        },
        { typeof(WorkflowWaitTemplateConfig), """{"Input":"released","PollIntervalSecondsOverride":5}""" },
        { typeof(WorkflowStoredTemplateConfig), """{"Input":"released","PollIntervalSecondsOverride":null,"Expression":"${x} > 1"}""" },
        { typeof(WorkflowPredicateWaitConfig), """{"Input":"x","Keys":["a","b"],"Host":{"k":[1,"é<>",null]}}""" },
        { typeof(WorkflowWaitForTriggerConfig), """{"TriggerIds":["t1","t2"]}""" },
        { typeof(WorkflowSleepConfig), """{"DurationMs":1000,"WakeAtUtc":"2026-11-09T10:15:30.123+02:00"}""" },
        { typeof(Dictionary<string, object?>), """{"a":1,"b":[true,null,"x <é>"],"c":{"d":1.25}}""" },
        { typeof(IReadOnlyDictionary<Guid, Guid>), """{"0d6c1f3e-9a51-4b8e-8f43-2a1c5d7e9b10":"7f1d2c3b-4a5e-4f60-8172-93a4b5c6d7e8"}""" },
        { typeof(IReadOnlyList<CompilationDiagnostic>), "[]" },
        { typeof(IReadOnlyList<string>), """["Blocks","plugin:a"]""" },
    };

    [Theory]
    [MemberData(nameof(EngineDocuments))]
    public void An_engine_document_is_written_with_the_bytes_reflection_wrote(Type type, string json)
    {
        var reflection = ReflectionOptions();
        var value = JsonSerializer.Deserialize(json, reflection.GetTypeInfo(type));

        JsonSerializer.Serialize(value, GeneratedOnlyOptions().GetTypeInfo(type))
            .Should().Be(JsonSerializer.Serialize(value, reflection.GetTypeInfo(type)));
    }

    [Theory]
    [MemberData(nameof(EngineDocuments))]
    public void An_engine_document_is_read_as_reflection_read_it(Type type, string json)
    {
        var reflection = ReflectionOptions();

        var read = JsonSerializer.Deserialize(json, GeneratedOnlyOptions().GetTypeInfo(type));

        JsonSerializer.Serialize(read, reflection.GetTypeInfo(type))
            .Should().Be(JsonSerializer.Serialize(JsonSerializer.Deserialize(json, reflection.GetTypeInfo(type)), reflection.GetTypeInfo(type)));
    }

    [Fact]
    public void Port_values_without_metadata_of_their_own_are_written_as_reflection_wrote_them()
    {
        var values = new Dictionary<string, object?>
        {
            ["list"] = new List<long> { 1, 2 },
            ["map"] = PortMapOf(("b", 2.5), ("a", -1.0)),
            ["nested"] = new List<object?> { new Dictionary<string, object?> { ["k"] = "é<>" }, null, true },
            ["when"] = new DateTimeOffset(2026, 11, 9, 10, 15, 30, TimeSpan.FromHours(2)),
            ["empty"] = new object(),
        };

        JsonSerializer.Serialize(values, GeneratedOnlyOptions().GetTypeInfo(typeof(Dictionary<string, object?>)))
            .Should().Be(JsonSerializer.Serialize(values, ReflectionOptions().GetTypeInfo(typeof(Dictionary<string, object?>))));
    }

    [Fact]
    public void Scalars_the_resolver_knows_nothing_of_are_written_as_reflection_writes_them()
    {
        var values = new Dictionary<string, object?>
        {
            ["text"] = "é<>", ["flag"] = true, ["long"] = -7L, ["int"] = 7, ["short"] = (short)-3, ["byte"] = (byte)3,
            ["sbyte"] = (sbyte)-2, ["ushort"] = (ushort)4, ["uint"] = 5u, ["ulong"] = ulong.MaxValue, ["double"] = 1.25,
            ["float"] = 2.5f, ["decimal"] = 3.75m, ["offset"] = new DateTimeOffset(2026, 11, 9, 10, 15, 30, TimeSpan.FromHours(2)),
            ["instant"] = new DateTime(2026, 11, 9, 8, 15, 30, DateTimeKind.Utc), ["id"] = Guid.Parse("0d6c1f3e-9a51-4b8e-8f43-2a1c5d7e9b10"),
            ["element"] = JsonDocument.Parse("""{"k":[1,null]}""").RootElement,
        };
        var containerOnly = new JsonSerializerOptions
        {
            TypeInfoResolver = ContainerOnlyJsonContext.Default,
            Converters = { new PortValueJsonConverter() },
        };

        JsonSerializer.Serialize(values, containerOnly.GetTypeInfo(typeof(Dictionary<string, object?>)))
            .Should().Be(JsonSerializer.Serialize(values, ReflectionOptions().GetTypeInfo(typeof(Dictionary<string, object?>))));
    }

    [Fact]
    public void A_port_value_with_no_metadata_and_no_shape_is_refused_by_name()
    {
        var values = new Dictionary<string, object?> { ["v"] = new Opaque(1) };

        var write = () => JsonSerializer.Serialize(values, GeneratedOnlyOptions().GetTypeInfo(typeof(Dictionary<string, object?>)));

        write.Should().Throw<NotSupportedException>().WithMessage("A Opaque cannot be written as JSON here*");
    }

    [Fact]
    public void An_object_member_honours_the_options_refusal_of_a_repeated_member()
    {
        var strict = new JsonSerializerOptions(GeneratedOnlyOptions()) { AllowDuplicateProperties = false };

        var read = () => JsonSerializer.Deserialize("""{"a":{"k":1,"k":2}}""", strict.GetTypeInfo(typeof(Dictionary<string, object?>)));

        read.Should().Throw<JsonException>();
    }

    private static System.Collections.IEnumerable PortMapOf(params (string Key, double Value)[] entries) =>
        WorkflowTypeVocabulary.Builtin.ClosedTypeOf(PortTerm.MapOf(PortTerm.Atom("Number")))!
            .CreateMap(entries.Select(entry => new KeyValuePair<string, object?>(entry.Key, entry.Value)));

    private static JsonSerializerOptions ReflectionOptions() => new()
    {
        PropertyNameCaseInsensitive = true,
        Converters = { new JsonStringEnumConverter() },
        TypeInfoResolver = new DefaultJsonTypeInfoResolver(),
    };

    private static JsonSerializerOptions GeneratedOnlyOptions() => new()
    {
        PropertyNameCaseInsensitive = true,
        TypeInfoResolver = JsonTypeInfoResolver.Combine(CoreJsonContext.Default, AbstractionsJsonContext.Default),
        Converters = { new PortValueJsonConverter() },
    };

    private sealed record Opaque(int Value);
}

[JsonSerializable(typeof(Dictionary<string, object?>))]
internal sealed partial class ContainerOnlyJsonContext : JsonSerializerContext;
