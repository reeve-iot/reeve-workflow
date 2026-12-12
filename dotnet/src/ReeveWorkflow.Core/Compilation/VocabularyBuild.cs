using System.Collections.Immutable;
using System.Text.Json.Serialization.Metadata;
using ReeveWorkflow.Abstractions;

namespace ReeveWorkflow.Core.Compilation;

internal sealed class VocabularyBuild(
    IReadOnlyList<(string Owner, WorkflowTypeRegistrationRecord Record)> entries, long generation,
    List<WorkflowRegistrationRefusal> refusals)
{
    internal const string HostOwner = "host";

    private readonly Dictionary<string, string> owners = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, Type> atomTypes = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> taken = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<(string, Type)> registeredClr = [];
    private readonly Dictionary<string, IReadOnlySet<WorkflowCapability>> claims = WorkflowTypeVocabulary.NewClaims();
    private readonly Dictionary<string, WorkflowLiteralForm> literals = WorkflowTypeVocabulary.NewLiterals();
    private readonly List<(string Owner, WorkflowTypeRecord Record)> accepted = [];
    private readonly List<(string Owner, WorkflowTypeConstructorRecord Record, IReadOnlyList<PortTerm> Args)> constructorEntries = [];
    private readonly Dictionary<string, ImmutableList<PortTerm>> termRows = new(StringComparer.OrdinalIgnoreCase);
    private PortTypeWideningTable table = PortTypeWideningTable.Builtin;

    public WorkflowTypeVocabulary? Run()
    {
        SeedLibraryNames();
        CollectRecordRefusals();
        if (Refused())
            return null;

        CollectNameClashes();
        if (Refused())
            return null;

        DeclareAtoms();
        DeclareConstructors();
        if (Refused())
            return null;

        CheckConstructorArguments();
        if (Refused())
            return null;

        AddWideningRows();
        if (Refused())
            return null;

        return Finish();
    }

    private bool Refused() => refusals.Count > 0;

    private void Refuse(string code, string name, string message) =>
        refusals.Add(new WorkflowRegistrationRefusal(code, name, message));

    private void SeedLibraryNames()
    {
        foreach (var (name, clr) in WorkflowTypeVocabulary.LibraryTypes)
        {
            owners[name] = WorkflowTypeVocabulary.Library;
            atomTypes[name] = clr;
            taken.Add(name);
        }
        foreach (var known in table.KnownTypes)
        {
            taken.Add(known.Name);
            foreach (var alias in table.AliasesOf(known))
                taken.Add(alias.Name);
        }
        taken.Add(PortTypeGrammar.Keyword);
    }

    private void CollectRecordRefusals()
    {
        foreach (var record in entries.Select(entry => entry.Record))
        {
            var own = RulesRefusals(record);
            if (own.Count == 0)
                own = ClaimRefusals(record);
            refusals.AddRange(own);
        }
    }

    private static IReadOnlyList<WorkflowRegistrationRefusal> RulesRefusals(WorkflowTypeRegistrationRecord record) =>
        record switch
        {
            WorkflowTypeRecord atom => atom.ValidateRules(),
            WorkflowTypeConstructorRecord constructor => constructor.ValidateRules(),
            _ => [new WorkflowRegistrationRefusal(
                WorkflowRegistrationCodes.PortTypeRegistrationInvalid, "", $"Unknown registration record {record.GetType().Name}.")],
        };

    private static IReadOnlyList<WorkflowRegistrationRefusal> ClaimRefusals(WorkflowTypeRegistrationRecord record) =>
        record switch
        {
            WorkflowTypeRecord atom => atom.ValidateClaims(),
            WorkflowTypeConstructorRecord constructor => constructor.ValidateClaims(),
            _ => [],
        };

    private void CollectNameClashes()
    {
        foreach (var record in entries.Select(entry => entry.Record))
        {
            var subject = record is WorkflowTypeRecord ? "Port type" : "Port type constructor";
            var name = record is WorkflowTypeRecord a ? a.Name : ((WorkflowTypeConstructorRecord)record).Name;
            foreach (var spelling in SpellingsOf(record))
            {
                if (taken.Add(spelling))
                    continue;

                Refuse(WorkflowRegistrationCodes.PortTypeNameClash, name,
                    $"{subject} '{name}' cannot be registered: the name '{spelling}' is already registered.");
            }
        }
    }

    private static IEnumerable<string> SpellingsOf(WorkflowTypeRegistrationRecord record) =>
        record switch
        {
            WorkflowTypeRecord atom => atom.Aliases.Prepend(atom.Name),
            WorkflowTypeConstructorRecord constructor => [constructor.Name],
            _ => [],
        };

    private void DeclareAtoms()
    {
        foreach (var (owner, record) in entries.Where(e => e.Record is WorkflowTypeRecord))
            DeclareAtom(owner, (WorkflowTypeRecord)record);
    }

    private void DeclareAtom(string owner, WorkflowTypeRecord atom)
    {
        try
        {
            table = table.Declaring(PortValueType.Of(atom.Name));
            foreach (var alias in atom.Aliases)
                table = table.WithAlias(PortValueType.Of(alias), PortValueType.Of(atom.Name));
        }
        catch (ArgumentException exception)
        {
            Refuse(CodeOf(exception), atom.Name, exception.Message);
            return;
        }

        owners[atom.Name] = owner;
        atomTypes[atom.Name] = atom.ClrType;
        claims[atom.Name] = new HashSet<WorkflowCapability>(atom.Claims ?? new HashSet<WorkflowCapability>());
        if (atom.Literal is { } atomForm)
            literals[atom.Name] = atomForm;
        registeredClr.Add((atom.Name, atom.ClrType));
        accepted.Add((owner, atom));
    }

    private void DeclareConstructors()
    {
        foreach (var (owner, record) in entries.Where(e => e.Record is WorkflowTypeConstructorRecord))
            DeclareConstructor(owner, (WorkflowTypeConstructorRecord)record);
    }

    private void DeclareConstructor(string owner, WorkflowTypeConstructorRecord constructor)
    {
        try
        {
            table = table.WithConstructor(constructor);
        }
        catch (ArgumentException exception)
        {
            Refuse(CodeOf(exception), constructor.Name, exception.Message);
            return;
        }

        owners[constructor.Name] = owner;
        claims[constructor.Name] = new HashSet<WorkflowCapability>(constructor.Claims ?? new HashSet<WorkflowCapability>());
        if (constructor.Literal is { } constructorForm)
            literals[constructor.Name] = constructorForm;
        constructorEntries.Add((owner, constructor, constructor.ReadAllowedArguments()));
    }

    private void CheckConstructorArguments()
    {
        foreach (var (owner, constructor, args) in constructorEntries)
        {
            for (var i = 0; i < args.Count; i++)
            {
                var written = constructor.AllowedArguments[i];
                var why = ArgumentRefusal(args[i], owner);
                if (why is not null)
                    Refuse(WorkflowRegistrationCodes.PortTypeRegistrationInvalid, constructor.Name,
                        $"Port type '{constructor.Name}' cannot be registered: its allowed argument '{written}' {why}.");
            }
        }
    }

    private string? ArgumentRefusal(PortTerm argument, string owner)
    {
        if (table.RefusalOf(argument) is { } unregistered)
            return $"leads nowhere: {unregistered.Message}";
        if (table.NonCanonicalSpelling(argument) is { } spelling)
            return $"is not canonical: {spelling}";
        if (ForeignOwner(argument, owner, owners) is { } foreign)
            return OwnedElsewhere(foreign);
        return null;
    }

    private void AddWideningRows()
    {
        var probe = new WorkflowTypeVocabulary(generation, table, owners, atomTypes, termRows, registeredClr, claims, literals);
        foreach (var (owner, atom) in accepted)
        {
            var heads = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var target in atom.ReadWidensTo())
                AddWideningRow(owner, atom, target, probe, heads);
        }
    }

    private void AddWideningRow(
        string owner, WorkflowTypeRecord atom, PortTerm target, WorkflowTypeVocabulary probe, HashSet<string> heads)
    {
        var why = RowRefusal(atom, owner, target, table, probe, owners, heads);
        if (why is not null)
        {
            Refuse(WorkflowRegistrationCodes.PortTypeRegistrationInvalid, atom.Name,
                $"Port type '{atom.Name}' cannot be registered: widening row '{target}' {why}.");
            return;
        }

        var canonical = table.Canonicalize(target);
        if (canonical.Kind == PortTermKind.Atom)
            table = table.With(PortValueType.Of(atom.Name), [PortValueType.Of(canonical.Name)]);
        else
            termRows[atom.Name] = termRows.GetValueOrDefault(atom.Name, []).Add(canonical);
    }

    private WorkflowTypeVocabulary Finish()
    {
        var serializers = new Dictionary<string, JsonTypeInfo>(StringComparer.OrdinalIgnoreCase);
        foreach (var (_, atom) in accepted)
        {
            if (atom.JsonTypeInfo is { } info)
                serializers[atom.Name] = info;
        }

        foreach (var (_, constructor, _) in constructorEntries)
        {
            if (constructor.JsonTypeInfo is { } info)
                serializers[constructor.Name] = info;
        }

        foreach (var info in serializers.Values)
            HostJsonTypes.Add(info);
        return new WorkflowTypeVocabulary(generation, table, owners, atomTypes, termRows, registeredClr, claims, literals) { JsonTypeInfos = serializers };
    }

    private static string OwnedElsewhere(string foreign) =>
        $"is owned by {foreign}; a record references only library types, host types and types of its own owner";

    private static string? ForeignOwner(PortTerm term, string owner, Dictionary<string, string> owners)
    {
        for (var node = term; node is not null; node = node.LastArgument)
        {
            if (node.Kind is PortTermKind.Atom or PortTermKind.Constructor && !node.IsCollection
                && owners.TryGetValue(node.Name, out var held)
                && held != WorkflowTypeVocabulary.Library && held != HostOwner && held != owner)
                return held;
        }

        return null;
    }

    private static string? RowRefusal(
        WorkflowTypeRecord source, string owner, PortTerm target, PortTypeWideningTable table, WorkflowTypeVocabulary probe,
        Dictionary<string, string> owners, HashSet<string> heads)
    {
        if (table.RefusalOf(target) is { } unregistered)
            return $"leads nowhere: {unregistered.Message}";
        if (ForeignOwner(target, owner, owners) is { } foreign)
            return OwnedElsewhere(foreign);
        var canonical = table.Canonicalize(target);
        if (canonical.Kind == PortTermKind.Atom
            && WorkflowTypeVocabulary.LibraryTypes.Any(l => string.Equals(l.Name, canonical.Name, StringComparison.OrdinalIgnoreCase)))
            return "leads into a library type, which no host row may do";
        if (canonical.Kind == PortTermKind.Atom && string.Equals(canonical.Name, source.Name, StringComparison.OrdinalIgnoreCase))
            return "leads to the type itself";
        if (table.NonCanonicalSpelling(target) is { } spelling)
            return $"is not spelled canonically: {spelling}";
        if (probe.ClrTypeOf(canonical) is not { } clr)
            return "has no CLR type";
        if (!clr.IsAssignableFrom(source.ClrType))
            return $"leads to {clr.Name}, which {source.ClrType.Name} is not reference-assignable to";
        if (canonical.Kind == PortTermKind.Constructor && !heads.Add(canonical.Name))
            return $"is a second row into the constructor '{canonical.Name}'";
        return null;
    }

    private static string CodeOf(ArgumentException exception) =>
        exception.Message.StartsWith(WorkflowRegistrationCodes.PortTypeNameClash, StringComparison.Ordinal)
            ? WorkflowRegistrationCodes.PortTypeNameClash
            : WorkflowRegistrationCodes.PortTypeRegistrationInvalid;
}
