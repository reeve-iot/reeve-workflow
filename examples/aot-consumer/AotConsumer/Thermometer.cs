using System.Text.Json;
using System.Text.Json.Serialization;
using ReeveWorkflow.Abstractions;

namespace AotConsumer;

public readonly record struct Celsius(double Degrees);

[JsonSourceGenerationOptions(AllowDuplicateProperties = false)]
[JsonSerializable(typeof(Celsius))]
internal sealed partial class FixtureJsonContext : JsonSerializerContext;

[JsonSourceGenerationOptions(JsonSerializerDefaults.Web)]
[JsonSerializable(typeof(Celsius))]
[JsonSerializable(typeof(Dictionary<string, JsonElement>))]
internal sealed partial class FixtureWebJsonContext : JsonSerializerContext;

public sealed class ThermometerBlockFactory : IWorkflowBlockFactory
{
    public const string TypeId = "fixture.thermometer";

    public string BlockTypeId => TypeId;

    public string DisplayName => "Thermometer";

    public string Description => "Reads the rooms of the fixture's house.";

    public string Category => "Fixture";

    public IReadOnlyCollection<BlockPortDefinition> Inputs => [];

    public IReadOnlyCollection<BlockPortDefinition> Outputs =>
    [
        new("latest", "Latest reading", PortValueType.OfDeclaration("Celsius"), IsRequired: true),
        new("series", "Readings", PortValueType.OfDeclaration("Collection<Celsius>"), IsRequired: true),
        new("rooms", "Reading per room", PortValueType.OfDeclaration("Map<String,Celsius>"), IsRequired: true),
        new("missing", "A room that has no reading", PortValueType.OfDeclaration("Celsius?"), IsRequired: false),
    ];

    public bool IsIdempotent => true;

    public IWorkflowBlockPlugin Create() => new ThermometerBlock();

    private sealed class ThermometerBlock : IWorkflowBlockPlugin
    {
        public Task<IReadOnlyDictionary<string, object?>> ExecuteAsync(
            IReadOnlyDictionary<string, object?> inputs, WorkflowBlockContext context, CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyDictionary<string, object?>>(new Dictionary<string, object?>
            {
                ["latest"] = new Celsius(21.5),
                ["series"] = new List<Celsius> { new(19), new(20.25), new(21.5) },
                ["rooms"] = new Dictionary<string, Celsius> { ["kitchen"] = new(22), ["hall"] = new(18.5) },
                ["missing"] = null,
            });
    }
}
