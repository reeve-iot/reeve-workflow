using System.Diagnostics.CodeAnalysis;
using System.Text.Json.Serialization.Metadata;

namespace ReeveWorkflow.Abstractions;

/// <summary>What a host registers to teach the vocabulary an atom: its name, the CLR type a value of it has, the
/// spellings that read as it and the direct widening rows out of it. One record per atom; a constructor is a
/// <see cref="WorkflowTypeConstructorRecord"/>.</summary>
/// <remarks>Register it with <c>workflows.Seams.PortTypes.Add</c> at startup, or, from a plugin, through
/// <c>IWorkflowTypeRegistry.Register</c>.</remarks>
/// <param name="Name">A plain identifier that does not begin with <c>collection</c>, is not <c>Any</c>,
/// <c>Float</c> or <c>Expression</c> in any case, and names no registered atom, alias or constructor.</param>
/// <param name="ClrType">The CLR type a value of this atom has; <c>object</c> and <see cref="ValueType"/> are refused.</param>
public sealed record WorkflowTypeRecord(
    string Name,
    [property: DynamicallyAccessedMembers(WorkflowCapabilityClaims.ClaimedMembers)]
    [param: DynamicallyAccessedMembers(WorkflowCapabilityClaims.ClaimedMembers)]
    Type ClrType) : WorkflowTypeRegistrationRecord
{
    /// <summary>A record for an atom whose values are the value type <typeparamref name="T"/>, equal to
    /// <c>new WorkflowTypeRecord(name, typeof(T))</c>. Built this way, the library knows the collection, map and nullable
    /// forms of <typeparamref name="T"/> without generating code at run time, which a NativeAOT process cannot do: there a
    /// value-type atom built with the constructor is refused as <c>port-type-registration-invalid</c>. A reference type needs
    /// no such record; use the constructor.</summary>
    /// <typeparam name="T">The CLR type a value of the atom has.</typeparam>
    /// <param name="name">The atom's name; the rules are those of the constructor's <c>Name</c>.</param>
    public static WorkflowTypeRecord For<[DynamicallyAccessedMembers(WorkflowCapabilityClaims.ClaimedMembers)] T>(string name)
        where T : struct
    {
        PortClrShape.Know<T>();
        return new WorkflowTypeRecord(name, typeof(T));
    }

    /// <summary>Further spellings that read as this atom in a stored name, each a plain identifier, none equal to
    /// <see cref="Name"/> in any case. A stored document must spell the type as <see cref="Name"/>: the compiler refuses
    /// an alias there as <c>port-type-alias</c> and names the canonical spelling, and nothing rewrites the document.</summary>
    public IReadOnlyList<string> Aliases { get; init; } = [];

    /// <summary>How a value of this atom is written as JSON; null when none is declared. A literal form and a
    /// <see cref="WorkflowCapability.JsonSerializable"/> claim each need one.</summary>
    public JsonTypeInfo? JsonTypeInfo { get; init; }

    /// <summary>How a literal of this atom is graded: the JSON shape it must have and, for a string, how its text is read.
    /// Without a form no literal is a literal of this atom, and every one written for a port of it is refused with
    /// <c>literal-port-value-invalid</c>. A form outside <see cref="WorkflowLiteralKind"/> and <see cref="WorkflowLiteralFormat"/>,
    /// a format on a form not graded as String, or a form without a <see cref="JsonTypeInfo"/> is refused as
    /// <c>port-type-registration-invalid</c>.</summary>
    public WorkflowLiteralForm? Literal { get; init; }

    /// <summary>The capabilities this atom claims: <see cref="WorkflowCapability.Comparable"/>, <see cref="WorkflowCapability.Equatable"/>
    /// and <see cref="WorkflowCapability.JsonSerializable"/>, each verified against <see cref="ClrType"/> when the record is
    /// registered. <c>Iterable</c> and <c>Numeric</c> are the library's, and claiming either is refused with
    /// <c>capability-claim-invalid</c>, as is a claim the CLR type does not bear out. Nothing is inferred from the CLR
    /// type's interfaces: a type that is not claimed implements nothing.</summary>
    public IReadOnlySet<WorkflowCapability> Claims { get; init; } = new HashSet<WorkflowCapability>();

    /// <summary>The terms a value of this atom may feed directly, one hop and one way: each a closed,
    /// non-nullable document term, spelled canonically, that is registered, that no library atom, <c>Json</c>
    /// included, spells, that is not a <c>Collection</c> term (a collection widens through its element), and whose
    /// CLR type this record's <see cref="ClrType"/> is reference-assignable to. At most one row leads into any one
    /// constructor head. A target owned by neither the library, the host nor this record's own owner is refused.</summary>
    public IReadOnlyList<string> WidensTo { get; init; } = [];

    /// <summary>Every rule this record breaks on its own, in the order a host reads them; empty when the record
    /// is acceptable. Whether its names are free, and whether its rows lead anywhere, are the vocabulary's questions.</summary>
    public IReadOnlyList<WorkflowRegistrationRefusal> Validate() => [.. ValidateRules(), .. ValidateClaims()];

    internal IReadOnlyList<WorkflowRegistrationRefusal> ValidateClaims() =>
        [.. WorkflowCapabilityClaims.Verify("Port type", Name, ClrType, Claims, JsonTypeInfo)];

    internal IReadOnlyList<WorkflowRegistrationRefusal> ValidateRules() =>
        [.. NameFaults().Concat(ClrTypeFaults()).Concat(LiteralFaults()).Concat(JsonTypeInfoFaults())
            .Concat(AliasFaults()).Concat(WideningFaults()).Select(Refusal)];

    private WorkflowRegistrationRefusal Refusal(string why) => new(
        WorkflowRegistrationCodes.PortTypeRegistrationInvalid, Name ?? "",
        $"Port type '{Name}' cannot be registered: {why}{(why.EndsWith('.') ? "" : ".")}");

    private IEnumerable<string> NameFaults()
    {
        if (Name is null || !PortTypeGrammar.IsIdentifier(Name))
            yield return "it is not a name";
        else if (Name.StartsWith(PortTypeGrammar.Keyword, StringComparison.OrdinalIgnoreCase))
            yield return "names starting with 'collection' are reserved";
        else if (string.Equals(Name, PortTypeGrammar.MapKeyword, StringComparison.OrdinalIgnoreCase))
            yield return "Map is the library's built-in constructor";
        else if (Reserved(Name) is { } reserved)
            yield return reserved;
    }

    private IEnumerable<string> ClrTypeFaults()
    {
        if (ClrType is null)
            yield return "it names no CLR type";
        else if (WorkflowTypeRegistrationRecordRules.HasUniversalClrType(ClrType))
            yield return $"CLR type '{ClrType.Name}' admits every value";
        else if (WorkflowTypeRegistrationRecordRules.UncomposedValueType(ClrType, "WorkflowTypeRecord", Name) is { } uncomposed)
            yield return uncomposed;
    }

    private IEnumerable<string> LiteralFaults()
    {
        if (WorkflowTypeRegistrationRecordRules.LiteralRefusal(Literal, JsonTypeInfo) is { } refusal)
            yield return refusal;
    }

    private IEnumerable<string> JsonTypeInfoFaults()
    {
        if (WorkflowTypeRegistrationRecordRules.JsonTypeInfoRefusal(JsonTypeInfo, ClrType) is { } mismatch)
            yield return mismatch;
    }

    private IEnumerable<string> AliasFaults()
    {
        foreach (var alias in Aliases ?? [])
        {
            if (AliasFault(alias) is { } fault)
                yield return fault;
        }
    }

    private string? AliasFault(string? alias)
    {
        if (alias is not null && string.Equals(alias, PortTypeGrammar.MapKeyword, StringComparison.OrdinalIgnoreCase))
            return $"alias '{alias}': Map is the library's built-in constructor";
        if (alias is null || !PortTypeGrammar.IsAtom(alias))
            return $"alias '{alias}' is not a plain name";
        if (Reserved(alias) is { } reserved)
            return $"alias '{alias}': {reserved}";
        return string.Equals(alias, Name, StringComparison.OrdinalIgnoreCase) ? $"alias '{alias}' is the name itself" : null;
    }

    private IEnumerable<string> WideningFaults()
    {
        foreach (var row in WidensTo ?? [])
        {
            if (WideningFault(row) is { } fault)
                yield return fault;
        }
    }

    private static string? WideningFault(string row)
    {
        if (!PortTerm.TryParse(row, PortTermGrammar.Document, out var term, out var error))
            return $"widening row '{row}' is not a closed term: {error.Message}";
        if (term.IsNullable)
            return $"widening row '{row}' is nullable; a row's target is never nullable";
        if (ReservedPortTypeNames.In(term) is { } reserved)
            return $"widening row '{row}' names the reserved name '{reserved}'";
        if (term.IsCollection)
            return $"widening row '{row}' leads into a collection; a collection widens through its element, never by a row";
        if (term.IsMap)
            return $"widening row '{row}' leads into a map; a map widens through its value, never by a row";
        return HoldsJson(term) ? $"widening row '{row}' holds Json, which a value reaches by being serializable, never by a row" : null;
    }

    internal static string? Reserved(string name)
    {
        if (string.Equals(name, "Any", StringComparison.OrdinalIgnoreCase)) return "Any is a reserved name";
        if (string.Equals(name, "Float", StringComparison.OrdinalIgnoreCase)) return "Float is a reserved name";
        if (string.Equals(name, "Expression", StringComparison.OrdinalIgnoreCase))
            return "Expression is the library's and no host may register it";
        return null;
    }

    internal IReadOnlyList<PortTerm> ReadWidensTo() =>
        [.. WidensTo.Select(row => PortTerm.Parse(row, PortTermGrammar.Document))];

    /// <summary>Whether this term contains Json at any constructor depth.</summary>
    public static bool HoldsJson(PortTerm term)
    {
        for (var node = term; node is not null; node = node.LastArgument)
            if (node.Kind == PortTermKind.Atom && string.Equals(node.Name, "Json", StringComparison.OrdinalIgnoreCase))
                return true;
        return false;
    }
}

internal static class WorkflowTypeRegistrationRecordRules
{
    internal static bool HasUniversalClrType(Type? type) => type == typeof(object) || type == typeof(ValueType);

    internal static string? UncomposedValueType(Type type, string record, string? name) =>
        PortClrShape.CanCompose(type)
            ? null
            : $"its CLR type '{type.Name}' is a value type, and this process cannot generate code at run time (NativeAOT) to "
                + $"build its collections, maps and nullable form; build the record with {record}.For<{type.Name}>(\"{name}\")";

    internal static string? LiteralRefusal(WorkflowLiteralForm? literal, JsonTypeInfo? info)
    {
        if (literal?.Refusal() is { } refusal)
            return refusal;
        return literal is not null && info is null ? "a literal form needs a JsonTypeInfo to read its literals" : null;
    }

    internal static string? JsonTypeInfoRefusal(JsonTypeInfo? info, Type? clrType)
    {
        if (info is null || clrType is null)
            return null;
        if (info.Type != clrType)
            return $"its JsonTypeInfo describes {info.Type.Name}, not {clrType.Name}";
        return info.Kind != JsonTypeInfoKind.None && info.Options.AllowDuplicateProperties
            ? $"its JsonTypeInfo for {info.Type.Name} comes from options that let a repeated member name, or one that differs only in case, resolve to the last; "
                + "build it from JsonSerializerOptions with AllowDuplicateProperties = false"
            : null;
    }
}
