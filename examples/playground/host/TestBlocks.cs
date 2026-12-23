using ReeveWorkflow.Abstractions;

namespace Playground.Host;

internal sealed class EchoJsonBlockFactory : IWorkflowBlockFactory
{
    private const string ValueName = "Value";

    public string BlockTypeId => "dispatch.echo-json";
    public string DisplayName => "Echo JSON";
    public string Description => "Returns its input unchanged.";
    public string Category => "Freight";
    public bool IsIdempotent => true;
    public bool HasDynamicPorts => true;
    public IReadOnlyCollection<BlockPortDefinition> Inputs =>
        [new(ValueName, ValueName, PortValueType.String, false)];
    public IReadOnlyCollection<BlockPortDefinition> Outputs =>
        [new(ValueName, ValueName, PortValueType.String, false)];
    public IReadOnlyCollection<BlockConfigFieldDefinition> ConfigurationSchema =>
    [
        new(ValueName, ValueName, ConfigFieldType.String, Required: false),
        new("InputPorts", "Input Ports", ConfigFieldType.String, Required: false),
        new("OutputPorts", "Output Ports", ConfigFieldType.String, Required: false),
    ];
    public IWorkflowBlockPlugin Create() => new EchoJsonBlock();
}

internal sealed class EchoJsonBlock : IWorkflowBlockPlugin
{
    public Task<IReadOnlyDictionary<string, object?>> ExecuteAsync(
        IReadOnlyDictionary<string, object?> inputs, WorkflowBlockContext context,
        CancellationToken cancellationToken)
    {
        var value = inputs.TryGetValue("Value", out var input) ? input : null;
        return Task.FromResult<IReadOnlyDictionary<string, object?>>(
            new Dictionary<string, object?> { ["Value"] = value });
    }
}

internal sealed class EnumFieldBlockFactory : IWorkflowBlockFactory
{
    public string BlockTypeId => "dispatch.enum-field";
    public string DisplayName => "Sets Mode";
    public string Description => "Test block with one Enum configuration field.";
    public string Category => "Freight";
    public bool IsIdempotent => true;
    public IReadOnlyCollection<BlockPortDefinition> Inputs => [];
    public IReadOnlyCollection<BlockPortDefinition> Outputs => [];
    public IReadOnlyCollection<BlockConfigFieldDefinition> ConfigurationSchema =>
    [
        new("Kind", "Kind", ConfigFieldType.Enum, Required: false) { AllowedValues = ["Toggle", "Dim", "Scene"] },
    ];
    public IWorkflowBlockPlugin Create() => new EnumFieldBlock();
}

internal sealed class EnumFieldBlock : IWorkflowBlockPlugin
{
    public Task<IReadOnlyDictionary<string, object?>> ExecuteAsync(
        IReadOnlyDictionary<string, object?> inputs, WorkflowBlockContext context,
        CancellationToken cancellationToken) =>
        Task.FromResult<IReadOnlyDictionary<string, object?>>(new Dictionary<string, object?>());
}

internal sealed class RequireLabelBlockFactory : IWorkflowBlockFactory
{
    public string BlockTypeId => "dispatch.require-label";
    public string DisplayName => "Requires Label";
    public string Description => "Test block with one required configuration field.";
    public string Category => "Freight";
    public bool IsIdempotent => true;
    public IReadOnlyCollection<BlockPortDefinition> Inputs => [];
    public IReadOnlyCollection<BlockPortDefinition> Outputs => [];
    public IReadOnlyCollection<BlockConfigFieldDefinition> ConfigurationSchema =>
    [
        new("Label", "Label", ConfigFieldType.String, Required: true),
    ];
    public IWorkflowBlockPlugin Create() => new RequireLabelBlock();
}

internal sealed class RequireLabelBlock : IWorkflowBlockPlugin
{
    public Task<IReadOnlyDictionary<string, object?>> ExecuteAsync(
        IReadOnlyDictionary<string, object?> inputs, WorkflowBlockContext context,
        CancellationToken cancellationToken) =>
        Task.FromResult<IReadOnlyDictionary<string, object?>>(new Dictionary<string, object?>());
}
