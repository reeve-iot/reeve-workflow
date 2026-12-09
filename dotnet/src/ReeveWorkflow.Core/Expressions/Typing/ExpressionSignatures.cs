using System.Collections.Frozen;
using ReeveWorkflow.Abstractions;

namespace ReeveWorkflow.Core.Expressions;

internal enum ExpressionSignatureKind
{
    Operator,
    Function,
}

internal sealed record ExpressionSignature(
    string Id, ExpressionSignatureKind Kind, string Name, IReadOnlyList<string> Parameters, string Result,
    IReadOnlyList<string> Failures, bool Variadic = false, string? Capability = null)
{
    public bool IsGeneric => Parameters.Any(p => p.StartsWith('$'));

    public string Render() => Kind switch
    {
        ExpressionSignatureKind.Function => $"{Name}({string.Join(", ", Parameters)}{(Variadic ? "…" : "")}) -> {Result}",
        _ when Parameters.Count == 1 => $"{Name}{Parameters[0]} -> {Result}",
        _ => $"{string.Join($" {Name} ", Parameters)} -> {Result}",
    };

    public bool Takes(IReadOnlyList<PortTerm> arguments)
    {
        if (IsGeneric || (Variadic ? arguments.Count < Parameters.Count : arguments.Count != Parameters.Count))
            return false;
        for (var i = 0; i < arguments.Count; i++)
        {
            if (!string.Equals(Parameters[Math.Min(i, Parameters.Count - 1)], arguments[i].ToString(), StringComparison.Ordinal))
                return false;
        }

        return true;
    }
}

internal static class ExpressionSignatures
{
    private const string NumberType = "Number";
    private const string StringType = "String";
    private const string BooleanType = "Boolean";
    private const string DateTimeType = "DateTime";
    private const string Overflow = "overflow";
    private const string TooLarge = "too-large";
    private const string ToStringName = "toString";

    public static IReadOnlyList<ExpressionSignature> All { get; } =
    [
        new("int-add", ExpressionSignatureKind.Operator, "+", ["Int", "Int"], "Int", [Overflow]),
        new("number-add", ExpressionSignatureKind.Operator, "+", [NumberType, NumberType], NumberType, [Overflow]),
        new("string-concat", ExpressionSignatureKind.Operator, "+", [StringType, StringType], StringType, [TooLarge]),
        new("int-sub", ExpressionSignatureKind.Operator, "-", ["Int", "Int"], "Int", [Overflow]),
        new("number-sub", ExpressionSignatureKind.Operator, "-", [NumberType, NumberType], NumberType, [Overflow]),
        new("int-mul", ExpressionSignatureKind.Operator, "*", ["Int", "Int"], "Int", [Overflow]),
        new("number-mul", ExpressionSignatureKind.Operator, "*", [NumberType, NumberType], NumberType, [Overflow]),
        new("int-rem", ExpressionSignatureKind.Operator, "%", ["Int", "Int"], "Int", ["division-by-zero"]),
        new("number-rem", ExpressionSignatureKind.Operator, "%", [NumberType, NumberType], NumberType, ["division-by-zero"]),
        new("number-div", ExpressionSignatureKind.Operator, "/", [NumberType, NumberType], NumberType, ["division-by-zero", Overflow]),
        new("int-neg", ExpressionSignatureKind.Operator, "-", ["Int"], "Int", [Overflow]),
        new("number-neg", ExpressionSignatureKind.Operator, "-", [NumberType], NumberType, []),
        new("lt-int", ExpressionSignatureKind.Operator, "<", ["Int", "Int"], BooleanType, []),
        new("lt-number", ExpressionSignatureKind.Operator, "<", [NumberType, NumberType], BooleanType, []),
        new("lt-string", ExpressionSignatureKind.Operator, "<", [StringType, StringType], BooleanType, []),
        new("lt-datetime", ExpressionSignatureKind.Operator, "<", [DateTimeType, DateTimeType], BooleanType, []),
        new("le-int", ExpressionSignatureKind.Operator, "<=", ["Int", "Int"], BooleanType, []),
        new("le-number", ExpressionSignatureKind.Operator, "<=", [NumberType, NumberType], BooleanType, []),
        new("le-string", ExpressionSignatureKind.Operator, "<=", [StringType, StringType], BooleanType, []),
        new("le-datetime", ExpressionSignatureKind.Operator, "<=", [DateTimeType, DateTimeType], BooleanType, []),
        new("gt-int", ExpressionSignatureKind.Operator, ">", ["Int", "Int"], BooleanType, []),
        new("gt-number", ExpressionSignatureKind.Operator, ">", [NumberType, NumberType], BooleanType, []),
        new("gt-string", ExpressionSignatureKind.Operator, ">", [StringType, StringType], BooleanType, []),
        new("gt-datetime", ExpressionSignatureKind.Operator, ">", [DateTimeType, DateTimeType], BooleanType, []),
        new("ge-int", ExpressionSignatureKind.Operator, ">=", ["Int", "Int"], BooleanType, []),
        new("ge-number", ExpressionSignatureKind.Operator, ">=", [NumberType, NumberType], BooleanType, []),
        new("ge-string", ExpressionSignatureKind.Operator, ">=", [StringType, StringType], BooleanType, []),
        new("ge-datetime", ExpressionSignatureKind.Operator, ">=", [DateTimeType, DateTimeType], BooleanType, []),
        new("equal", ExpressionSignatureKind.Operator, "==", ["$T", "$T"], BooleanType, [], Capability: "Equatable"),
        new("not-equal", ExpressionSignatureKind.Operator, "!=", ["$T", "$T"], BooleanType, [], Capability: "Equatable"),
        new("and", ExpressionSignatureKind.Operator, "&&", [BooleanType, BooleanType], BooleanType, []),
        new("or", ExpressionSignatureKind.Operator, "||", [BooleanType, BooleanType], BooleanType, []),
        new("not", ExpressionSignatureKind.Operator, "!", [BooleanType], BooleanType, []),
        new("conditional", ExpressionSignatureKind.Operator, "?:", [BooleanType, "$T", "$T"], "LUB($T)", []),
        new("coalesce", ExpressionSignatureKind.Operator, "??", ["$T?", "$T"], "LUB($T)", []),
        new("min-int", ExpressionSignatureKind.Function, "min", ["Int"], "Int", [], Variadic: true),
        new("min-number", ExpressionSignatureKind.Function, "min", [NumberType], NumberType, [], Variadic: true),
        new("max-int", ExpressionSignatureKind.Function, "max", ["Int"], "Int", [], Variadic: true),
        new("max-number", ExpressionSignatureKind.Function, "max", [NumberType], NumberType, [], Variadic: true),
        new("abs-int", ExpressionSignatureKind.Function, "abs", ["Int"], "Int", [Overflow]),
        new("abs-number", ExpressionSignatureKind.Function, "abs", [NumberType], NumberType, []),
        new("round-number", ExpressionSignatureKind.Function, "round", [NumberType], "Int", [Overflow]),
        new("round-int", ExpressionSignatureKind.Function, "round", ["Int"], "Int", []),
        new("floor-number", ExpressionSignatureKind.Function, "floor", [NumberType], "Int", [Overflow]),
        new("floor-int", ExpressionSignatureKind.Function, "floor", ["Int"], "Int", []),
        new("ceil-number", ExpressionSignatureKind.Function, "ceil", [NumberType], "Int", [Overflow]),
        new("ceil-int", ExpressionSignatureKind.Function, "ceil", ["Int"], "Int", []),
        new("len", ExpressionSignatureKind.Function, "len", [StringType], "Int", []),
        new("contains", ExpressionSignatureKind.Function, "contains", [StringType, StringType], BooleanType, []),
        new("starts-with", ExpressionSignatureKind.Function, "startsWith", [StringType, StringType], BooleanType, []),
        new("ends-with", ExpressionSignatureKind.Function, "endsWith", [StringType, StringType], BooleanType, []),
        new("to-number-int", ExpressionSignatureKind.Function, "toNumber", ["Int"], NumberType, []),
        new("to-number-string", ExpressionSignatureKind.Function, "toNumber", [StringType], "Number?", []),
        new("to-string-boolean", ExpressionSignatureKind.Function, ToStringName, [BooleanType], StringType, []),
        new("to-string-int", ExpressionSignatureKind.Function, ToStringName, ["Int"], StringType, []),
        new("to-string-number", ExpressionSignatureKind.Function, ToStringName, [NumberType], StringType, []),
        new("to-string-string", ExpressionSignatureKind.Function, ToStringName, [StringType], StringType, []),
        new("to-string-datetime", ExpressionSignatureKind.Function, ToStringName, [DateTimeType], StringType, []),
        new("to-json-text", ExpressionSignatureKind.Function, "toJsonText", ["$T"], StringType, [TooLarge], Capability: "JsonSerializable"),
        new("parse-json", ExpressionSignatureKind.Function, "parseJson", [StringType], "Json?", ["json-parse"]),
        new("json-path", ExpressionSignatureKind.Function, "jsonPath", ["Json?", StringType, StringType], "$type", ["value-absent", "narrowing", TooLarge]),
        new("json-path-text", ExpressionSignatureKind.Function, "jsonPathText", ["Json?", StringType, StringType], "$type", ["value-absent", "narrowing", TooLarge]),
    ];

    private static readonly FrozenDictionary<string, ExpressionSignature> ById = All.ToFrozenDictionary(s => s.Id, StringComparer.Ordinal);

    public static ExpressionSignature Get(string id) => ById[id];

    public static ExpressionSignature? Bind(ExpressionSignatureKind kind, string name, IReadOnlyList<PortTerm> arguments) =>
        All.FirstOrDefault(s => s.Kind == kind && s.Name == name && s.Takes(arguments));

    public static IReadOnlyList<ExpressionSignature> Candidates(ExpressionSignatureKind kind, string name, int arity)
    {
        var named = All.Where(s => s.Kind == kind && s.Name == name).ToList();
        var fitting = named.Where(s => s.Variadic ? arity >= s.Parameters.Count : arity == s.Parameters.Count).ToList();
        return fitting.Count > 0 ? fitting : named;
    }

    public static bool IsFunction(string name) => All.Any(s => s.Kind == ExpressionSignatureKind.Function && s.Name == name);

    public static PortTerm ResultOf(ExpressionSignature signature) =>
        PortTerm.Parse(signature.Result, PortTermGrammar.Document);

    internal static string Describe(IEnumerable<PortTerm> terms) =>
        string.Join(", ", terms.Select(t => t.ToString()));
}
