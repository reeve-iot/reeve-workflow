using Microsoft.Extensions.DependencyInjection;
using ReeveWorkflow.Abstractions;
using ReeveWorkflow.Core.Execution;
using ReeveWorkflow.Core.Hosting;

namespace ReeveWorkflow.Machine.Tests.Leaf;

internal sealed class SourceBlock : IWorkflowBlockFactory, IWorkflowBlockPlugin
{
    public const string Id = "src";

    public string BlockTypeId => Id;
    public string DisplayName => Id;
    public string Description => "";
    public string Category => "test";
    public bool IsIdempotent => true;
    public IReadOnlyCollection<BlockPortDefinition> Inputs => [];

    public IReadOnlyCollection<BlockPortDefinition> Outputs =>
    [
        new("Items", "Items", PortValueType.OfDeclaration("Collection<Int>"), false),
        new("Whole", "Whole", PortValueType.Int, false),
        new("Num", "Num", PortValueType.Number, false),
        new("Flag", "Flag", PortValueType.Boolean, false),
        new("Text", "Text", PortValueType.String, false),
        new("BoolText", "BoolText", PortValueType.String, false),
        new("Doc", "Doc", PortValueType.String, false),
    ];

    public IWorkflowBlockPlugin Create() => this;

    public Task<IReadOnlyDictionary<string, object?>> ExecuteAsync(
        IReadOnlyDictionary<string, object?> inputs, WorkflowBlockContext context, CancellationToken cancellationToken) =>
        Task.FromResult<IReadOnlyDictionary<string, object?>>(new Dictionary<string, object?>
        {
            ["Items"] = context.Types["Items"].CreateList([1L, 3L, 2L, 5L, 4L]),
            ["Whole"] = 7L,
            ["Num"] = 2.5,
            ["Flag"] = true,
            ["Text"] = "42",
            ["BoolText"] = "true",
            ["Doc"] = """{"a":[1,2]}""",
        });
}

internal sealed record ContextSnapshot(
    Guid ExecutionId, Guid UserId, string? NodeId, IReadOnlyDictionary<string, string> Types, IReadOnlyList<string> DeclaredOutputs,
    IReadOnlyDictionary<string, string> OutputTypes, bool HasSubCanvasExecutor, IReadOnlyDictionary<string, object?> Evaluated,
    IReadOnlyDictionary<string, string> Revealed, IReadOnlyList<string> AsyncLocalsSet, bool Sandboxed, bool HasHostServices);

internal sealed class ProbeBlock : IWorkflowBlockFactory, IWorkflowBlockPlugin
{
    public const string Id = "probe";

    public List<ContextSnapshot> Seen { get; } = [];

    public string BlockTypeId => Id;
    public string DisplayName => Id;
    public string Description => "";
    public string Category => "test";
    public bool IsIdempotent => true;

    public IReadOnlyCollection<BlockPortDefinition> Inputs =>
    [
        new("Prev", "Prev", PortValueType.OfDeclaration("Expression<String>"), false),
        new("Param", "Param", PortValueType.OfDeclaration("Expression<String?>"), false),
        new("Start", "Start", PortValueType.OfDeclaration("Expression<String?>"), false),
        new("Topic", "Topic", PortValueType.OfDeclaration("Expression<String>"), false),
        new("Exec", "Exec", PortValueType.OfDeclaration("Expression<String>"), false),
        new("When", "When", PortValueType.OfDeclaration("Expression<DateTime>"), false),
        new("Key", "Key", PortValueType.MapOf(PortValueType.String), false) { SecretValues = true },
    ];

    public IReadOnlyCollection<BlockPortDefinition> Outputs => [new("Done", "Done", PortValueType.Boolean, false)];

    public IWorkflowBlockPlugin Create() => this;

    private static IReadOnlyDictionary<string, object?> Evaluated(WorkflowBlockContext context, IReadOnlyDictionary<string, object?> inputs)
    {
        var none = new Dictionary<string, object?>();
        var evaluated = new Dictionary<string, object?>();
        foreach (var name in new[] { "Prev", "Param", "Start", "Topic", "Exec", "When" })
        {
            if (inputs.ContainsKey(name))
                evaluated[name] = context.Expressions.Evaluate(name, none);
        }

        return evaluated;
    }

    public async Task<IReadOnlyDictionary<string, object?>> ExecuteAsync(
        IReadOnlyDictionary<string, object?> inputs, WorkflowBlockContext context, CancellationToken cancellationToken)
    {
        var revealed = inputs.TryGetValue("Key", out var key) && key is IReadOnlyDictionary<string, string> entries
            ? await context.Secrets.RevealAsync("Key", entries, cancellationToken)
            : new Dictionary<string, string>();
        Seen.Add(new ContextSnapshot(
            context.ExecutionId, context.UserId, context.NodeId,
            context.Types.ToDictionary(entry => entry.Key, entry => entry.Value.Term.ToString()),
            context.DeclaredOutputs,
            (context.OutputTypes ?? new Dictionary<string, ClosedPortType>()).ToDictionary(entry => entry.Key, entry => entry.Value.Term.ToString()),
            context.SubCanvasExecutor is not null,
            Evaluated(context, inputs),
            revealed,
            AsyncLocalProbe.Set(), context.Services.GetService(typeof(SandboxMarker)) is not null, context.HostServices is not null));
        return new Dictionary<string, object?> { ["Done"] = true };
    }
}

internal sealed class RevealingCodec : IWorkflowSecretCodec
{
    public WorkflowSecretForm Classify(string value) =>
        value.StartsWith("enc:", StringComparison.Ordinal) ? WorkflowSecretForm.Protected : WorkflowSecretForm.Plain;

    public ValueTask<string> ProtectAsync(WorkflowSecretSite site, string plaintext, CancellationToken cancellationToken) =>
        ValueTask.FromResult("enc:" + plaintext);

    public ValueTask AdmitReferencesAsync(
        WorkflowSecretSave save, IReadOnlyList<string> bound, IReadOnlyList<string> unbound, CancellationToken cancellationToken) =>
        ValueTask.CompletedTask;

    public ValueTask<string> RevealAsync(WorkflowSecretSite site, string stored, CancellationToken cancellationToken) =>
        ValueTask.FromResult($"plain({stored.Substring(4)})@{site.NodeId}/{site.Input}/{site.Key}/{site.CanvasPath}");
}

internal sealed class AsyncLocalField(string name, object holder, System.Reflection.PropertyInfo value, Type valueType)
{
    public string Name { get; } = name;

    public bool IsDefault
    {
        get
        {
            var current = value.GetValue(holder);
            return current is null || (valueType.IsValueType && Equals(current, Activator.CreateInstance(valueType)));
        }
    }

    public IDisposable Arm()
    {
        value.SetValue(holder, NonDefault(valueType));
        return new Disarm(Reset);
    }

    private static object NonDefault(Type type)
    {
        var underlying = Nullable.GetUnderlyingType(type) ?? type;
        if (underlying.IsEnum)
            return Enum.GetValues(underlying).Cast<object>().First(item => !Equals(item, Activator.CreateInstance(underlying)));
        if (underlying.IsValueType)
            return Convert.ChangeType(1, underlying);
        if (underlying.IsInterface && underlying.IsGenericType)
        {
            var arguments = underlying.GetGenericArguments();
            var definition = underlying.GetGenericTypeDefinition();
            if (definition == typeof(IReadOnlyDictionary<,>))
                return Activator.CreateInstance(typeof(Dictionary<,>).MakeGenericType(arguments))!;
            if (definition == typeof(IReadOnlyList<>))
                return Array.CreateInstance(arguments[0], 0);
        }

        return System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(underlying);
    }

    private void Reset() => value.SetValue(
        holder, valueType.IsValueType && Nullable.GetUnderlyingType(valueType) is null ? Activator.CreateInstance(valueType) : null);

    private sealed class Disarm(Action reset) : IDisposable
    {
        public void Dispose() => reset();
    }
}

internal static class AsyncLocalProbe
{
    private static readonly Lazy<IReadOnlyList<AsyncLocalField>> All = new(Enumerate);

    public static IReadOnlyList<AsyncLocalField> Fields => All.Value;

    public static List<string> Set() => [.. Fields.Where(field => !field.IsDefault).Select(field => field.Name)];

    private static IReadOnlyList<AsyncLocalField> Enumerate()
    {
        var assemblies = new[]
        {
            typeof(WorkflowBlockContext).Assembly, typeof(WorkflowGraphExecutor).Assembly, typeof(ReeveWorkflow.Blocks.SubWorkflowBlock).Assembly,
            typeof(MachineProgram).Assembly,
        };
        var flags = System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.Public
            | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.DeclaredOnly;
        var fields = new List<AsyncLocalField>();
        foreach (var type in assemblies.SelectMany(assembly => assembly.GetTypes()))
        {
            foreach (var field in type.GetFields(flags))
            {
                if (!field.FieldType.IsGenericType || field.FieldType.GetGenericTypeDefinition() != typeof(AsyncLocal<>))
                    continue;
                fields.Add(new AsyncLocalField(
                    $"{type.FullName}.{field.Name}", field.GetValue(null)!, field.FieldType.GetProperty("Value")!,
                    field.FieldType.GetGenericArguments()[0]));
            }
        }

        return fields.OrderBy(field => field.Name, StringComparer.Ordinal).ToList();
    }
}

internal sealed class SandboxMarker;

internal sealed class FakeSandbox : IWorkflowBlockSandbox
{
    public Task<WorkflowBlockSandbox?> SandboxAsync(
        IWorkflowBlockFactory factory, IServiceProvider services, CancellationToken cancellationToken) =>
        Task.FromResult<WorkflowBlockSandbox?>(new WorkflowBlockSandbox(
            new FakeHostServices(),
            new ServiceCollection().AddSingleton(new SandboxMarker()).BuildServiceProvider(),
            inner => inner,
            inner => new Bang(inner)));

    private sealed class FakeHostServices : IWorkflowHostServices
    {
        public IReadOnlyCollection<string> GrantedPermissions => [];

        public T? TryGet<T>() where T : class => null;
    }

    private sealed class Bang(IWorkflowBlockExpressions inner) : IWorkflowBlockExpressions
    {
        public object? Evaluate(string input, IReadOnlyDictionary<string, object?> variables) =>
            Mark(inner.Evaluate(input, variables));

        private static object? Mark(object? value) => value is string text ? text + "!" : value;
    }
}
