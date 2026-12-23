using System.Collections;
using System.Text.Json;
using ReeveWorkflow.Abstractions;
using ReeveWorkflow.Core.Model;

namespace ReeveWorkflow.Core.Execution;

internal sealed record ForLoopPlan(double From, double To, double Step, long MaxIterations, IReadOnlyList<string> Collected)
{
    public bool Holds(double current) => (Step > 0 && current < To) || (Step < 0 && current > To);
}

internal sealed record IterateOverPlan(IEnumerable Items, long MaxItems, bool WritesResults);

internal static class ContainerRules
{
    public const int MaxBodyDepth = 10;

    public const long WhileDefaultMaxIterations = 100;

    public const long ForDefaultMaxIterations = 10_000;

    public const long IterateDefaultMaxItems = 10_000;

    public static string IfElseBranch(IReadOnlyDictionary<string, object?> inputs)
    {
        if (!inputs.TryGetValue("Condition", out var condObj) || condObj is not bool condition)
            throw new ArgumentException("Input 'Condition' is required and must be a boolean.");
        return condition ? "Then" : "Else";
    }

    public static string IfPresentBranch(IReadOnlyDictionary<string, object?> inputs) =>
        inputs.TryGetValue("Value", out var value) && value is not null ? "Present" : "Absent";

    public static long WhileMaxIterations(IReadOnlyDictionary<string, object?> inputs)
    {
        var maxIterations = Int(inputs, "MaxIterations") ?? WhileDefaultMaxIterations;
        if (maxIterations <= 0)
            throw new ArgumentException("'MaxIterations' must be greater than 0.");
        return maxIterations;
    }

    public static bool WhileContinues(IReadOnlyDictionary<string, object?> bodyOutputs)
    {
        if (!bodyOutputs.TryGetValue("Continue", out var continueObj))
            return false;
        if (continueObj is not bool continueLoop)
            throw new ArgumentException("Output 'Continue' cannot be read as Boolean.");
        return continueLoop;
    }

    public static InvalidOperationException WhileExceeded(long max) =>
        new($"WhileLoop exceeded the maximum iteration limit of {max}.");

    public static InvalidOperationException ForExceeded(long max) =>
        new($"ForLoop exceeded the maximum iteration limit of {max}.");

    public static InvalidOperationException IterateExceeded(long max) =>
        new($"IterateOver exceeded the maximum item limit of {max}.");

    public static ForLoopPlan ForPlan(
        IReadOnlyDictionary<string, object?> inputs, IEnumerable<string> declaredOutputs, IReadOnlyDictionary<string, ClosedPortType> types)
    {
        var from = Number(inputs, "From") ?? 0;
        var to = Number(inputs, "To") ?? throw new ArgumentException("'To' is required.");
        var step = Number(inputs, "Step") ?? 1;
        if (step == 0)
            throw new ArgumentException("'Step' must not be zero.");
        var maxIterations = Int(inputs, "MaxIterations") ?? ForDefaultMaxIterations;
        if (maxIterations <= 0)
            throw new ArgumentException("'MaxIterations' must be greater than 0.");
        var collected = declaredOutputs.Distinct(StringComparer.Ordinal).ToList();
        foreach (var name in collected)
            Writes(types, name);
        return new ForLoopPlan(from, to, step, maxIterations, collected);
    }

    public static IterateOverPlan IteratePlan(IReadOnlyDictionary<string, object?> inputs, IReadOnlyDictionary<string, ClosedPortType> types)
    {
        var collection = ReadCollection(inputs, "Collection");
        var maxItems = Int(inputs, "MaxItems") ?? IterateDefaultMaxItems;
        if (maxItems <= 0)
            throw new ArgumentException("'MaxItems' must be greater than 0.");
        return new IterateOverPlan(collection, maxItems, Writes(types, "Results", "$R"));
    }

    public static IEnumerable ReadCollection(IReadOnlyDictionary<string, object?> inputs, string input)
    {
        inputs.TryGetValue(input, out var raw);
        return raw switch
        {
            string or JsonElement { ValueKind: JsonValueKind.String } =>
                throw new ArgumentException($"Input '{input}' must be a collection, not text."),
            JsonElement { ValueKind: JsonValueKind.Array } array => (IEnumerable)WorkflowGraphHelpers.JsonToValue(array)!,
            JsonElement { ValueKind: JsonValueKind.Object } or IDictionary =>
                throw new ArgumentException($"Input '{input}' must be a collection, not an object."),
            not null when PortMaps.IsMap(raw) =>
                throw new ArgumentException($"Input '{input}' must be a collection, not an object."),
            IEnumerable collection => collection,
            _ => throw new ArgumentException($"Input '{input}' is required and must be an IEnumerable."),
        };
    }

    public static long? Int(IReadOnlyDictionary<string, object?> inputs, string port)
    {
        if (!inputs.TryGetValue(port, out var raw)) return null;
        if (RunTimeValueReading.TryInt(raw, out var integer))
            return integer;
        throw new ArgumentException($"Input '{port}' cannot be read as Int.");
    }

    public static double? Number(IReadOnlyDictionary<string, object?> inputs, string port)
    {
        if (!inputs.TryGetValue(port, out var raw)) return null;
        if (raw is double number)
            return number;
        throw new ArgumentException($"Input '{port}' cannot be read as Number.");
    }

    public static bool Writes(IReadOnlyDictionary<string, ClosedPortType> types, string output, string? boundBy = null)
    {
        RequireCompiled(types);
        if (types.ContainsKey(output))
            return true;
        if (boundBy is not null && !types.ContainsKey(boundBy))
            return false;
        throw new InvalidOperationException($"The type of output '{output}' is not known: the context of the compiled node holds none.");
    }

    public static IList Collection(IReadOnlyDictionary<string, ClosedPortType> types, string output, IEnumerable<object?> items)
    {
        RequireCompiled(types);
        return (types.TryGetValue(output, out var type)
            ? type
            : throw new InvalidOperationException($"The type of '{output}' is not known: the context of the compiled node holds none.")).CreateList(items);
    }

    private static void RequireCompiled(IReadOnlyDictionary<string, ClosedPortType> types)
    {
        if (types.Count == 0)
            throw new InvalidOperationException("The types of the node are not known: the node was not compiled.");
    }
}
