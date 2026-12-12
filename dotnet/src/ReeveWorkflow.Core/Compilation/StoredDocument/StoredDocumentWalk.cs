using System.Text.Json;

namespace ReeveWorkflow.Core.Compilation;

internal sealed class StoredDocumentWalk(PortTypeNameSite listSite)
{
    private static readonly JsonDocumentOptions ParseOptions = new() { MaxDepth = StoredDocumentLexer.MaxNesting };

    internal sealed class ReadFrame
    {
        public List<List<StoredPortTypeSite>> Nodes { get; } = [];
        public HashSet<string> NodeIds { get; } = new(StringComparer.Ordinal);
        public HashSet<string> EdgeIds { get; } = new(StringComparer.Ordinal);

        public List<StoredPortTypeSite> Projections { get; } = [];
    }

    private readonly List<CanvasPathSegment> canvasPath = [];
    private PortTypeNameSite listSite = listSite;
    private string prefix = "";
    private string? nodeId;
    private List<StoredPortTypeSite>? nodeSites;
    private ReadFrame? frame;
    private int index;
    private string? connectionTarget;
    private string? mapKey;

    public StoredDocumentFault? Fault { get; private set; }

    public List<StoredPortTypeSite> Sites { get; } = [];

    public List<ReadFrame> Frames { get; } = [];

    public bool Value(JsonElement value, StoredKind kind, bool nullable, string at)
    {
        if (kind is RefusedKind refused)
            return Fail(refused.Rule, at, refused.Detail);
        if (value.ValueKind == JsonValueKind.Null)
            return nullable || Fail(StoredDocumentRules.L7, at, $"null where {Describe(kind)} is required");

        switch (kind)
        {
            case StringKind text:
                return Text(value, text, at);
            case NumberKind:
                return Number(value, at);
            case BooleanKind:
                return Boolean(value, at);
            case AnyKind:
                return Numbers(value, at);
            case EnumKind names:
                return OneOf(value, names.Names, at);
            case ChoiceKind names:
                return OneOf(value, names.Names, at);
            case PortTypeKind:
                return PortTypeName(value, at);
            case ArrayKind array:
                return Array(value, array, at);
            case MapKind map:
                return Map(value, map, at);
            case ConfigKind:
                return Config(value, at);
            default:
                return Object(value, (ObjectKind)kind, at);
        }
    }

    private bool Text(JsonElement value, StringKind kind, string at)
    {
        if (value.ValueKind != JsonValueKind.String)
            return Fail(StoredDocumentRules.L7, at, $"{Describe(value)} where a string is required");
        return !kind.NonEmpty || value.GetString()!.Length > 0 || Fail(StoredDocumentRules.L7, at, "an empty string where a name is required");
    }

    private bool Number(JsonElement value, string at)
    {
        if (value.ValueKind != JsonValueKind.Number)
            return Fail(StoredDocumentRules.L7, at, $"{Describe(value)} where a number is required");
        return Numbers(value, at);
    }

    private bool Boolean(JsonElement value, string at) =>
        value.ValueKind is JsonValueKind.True or JsonValueKind.False
        || Fail(StoredDocumentRules.L7, at, $"{Describe(value)} where true or false is required");

    private bool OneOf(JsonElement value, IReadOnlyList<string> names, string at) =>
        (value.ValueKind == JsonValueKind.String && names.Contains(value.GetString()!, StringComparer.Ordinal))
        || Fail(StoredDocumentRules.L7, at, $"{Describe(value)} where one of {string.Join(", ", names)} is required");

    private bool PortTypeName(JsonElement value, string at) =>
        value.ValueKind == JsonValueKind.String
        || Fail(StoredDocumentRules.L7, at, $"{Describe(value)} where a port type name is required");

    public bool Embedded(string text, PortTypeNameSite site, string at)
    {
        var (outerPrefix, outerSite) = (prefix, listSite);
        prefix = prefix + at + "#";
        listSite = site;
        try
        {
            var bytes = StoredDocumentLexer.Lex(text, out var fault);
            if (bytes is null)
                return Fail(fault!.Rule, fault.Location, fault.Detail);

            using var document = JsonDocument.Parse(bytes, ParseOptions);
            var outerIndex = index;
            var read = Value(document.RootElement, StoredDocumentSchema.PortList, nullable: false, "");
            index = outerIndex;
            return read;
        }
        finally
        {
            (prefix, listSite) = (outerPrefix, outerSite);
        }
    }

    private bool Array(JsonElement value, ArrayKind kind, string at)
    {
        if (value.ValueKind != JsonValueKind.Array)
            return Fail(StoredDocumentRules.L7, at, $"{Describe(value)} where an array is required");

        var i = 0;
        foreach (var element in value.EnumerateArray())
        {
            index = i;
            if (!Value(element, kind.Element, nullable: false, JsonPointer.Append(at, i)))
                return false;
            i++;
        }

        return true;
    }

    private bool Map(JsonElement value, MapKind kind, string at)
    {
        if (value.ValueKind != JsonValueKind.Object)
            return Fail(StoredDocumentRules.L7, at, $"{Describe(value)} where an object is required");

        var typeArgumentIndex = 0;
        foreach (var property in value.EnumerateObject())
        {
            if (kind.Role == StoredRole.TypeArguments)
            {
                if (!Value(property.Value, kind.Value, nullable: false, JsonPointer.Append(at, property.Name)))
                    return false;
                var raw = property.Value.GetString();
                var added = new StoredPortTypeSite(PortTypeNameSite.TypeArgument, prefix + JsonPointer.Append(at, property.Name), [.. canvasPath], nodeId, property.Name, typeArgumentIndex++, raw, false);
                Sites.Add(added);
                nodeSites?.Add(added);
                continue;
            }
            if (kind.Role == StoredRole.SubCanvases)
                canvasPath.Add(new CanvasPathSegment(nodeId ?? "", property.Name));
            var outerKey = mapKey;
            mapKey = property.Name;
            var read = Value(property.Value, kind.Value, nullable: false, JsonPointer.Append(at, property.Name));
            mapKey = outerKey;
            if (kind.Role == StoredRole.SubCanvases)
                canvasPath.RemoveAt(canvasPath.Count - 1);
            if (!read)
                return false;
        }

        return true;
    }

    private bool Config(JsonElement value, string at)
    {
        if (value.ValueKind != JsonValueKind.Object)
            return Fail(StoredDocumentRules.L7, at, $"{Describe(value)} where an object is required");

        return value.EnumerateObject().All(property => ConfigEntry(property, at));
    }

    private bool ConfigEntry(JsonProperty property, string at)
    {
        var entryAt = JsonPointer.Append(at, property.Name);
        var site = property.Name switch
        {
            StoredDocumentSchema.InputPortsKey => PortTypeNameSite.DynamicInputPort,
            StoredDocumentSchema.OutputPortsKey => PortTypeNameSite.DynamicOutputPort,
            _ => (PortTypeNameSite?)null,
        };
        return site is { } portSite ? PortListEntry(property.Value, portSite, entryAt) : Setting(property.Value, entryAt);
    }

    private bool Setting(JsonElement value, string at)
    {
        if (value.ValueKind == JsonValueKind.Null)
            return Fail(StoredDocumentRules.L7, at, "null where removing the configuration key is required");
        return Numbers(value, at);
    }

    private bool PortListEntry(JsonElement value, PortTypeNameSite site, string at)
    {
        if (value.ValueKind != JsonValueKind.String)
            return Fail(StoredDocumentRules.L7, at, $"{Describe(value)} where a port list written as a string is required");
        if (value.GetString() is not { Length: > 0 } text)
            return Fail(StoredDocumentRules.L7, at, "an empty port list where the empty array string is required");
        return Embedded(text, site, at);
    }

    private bool Object(JsonElement value, ObjectKind kind, string at)
    {
        if (value.ValueKind != JsonValueKind.Object)
            return Fail(StoredDocumentRules.L7, at, $"{Describe(value)} where {Describe(kind)} is required");

        var entryIndex = index;
        var (outerFrame, outerNodeId, outerSites, outerTarget) = (frame, nodeId, nodeSites, connectionTarget);
        Enter(value, kind);
        try
        {
            var present = new HashSet<string>(StringComparer.Ordinal);
            return Members(value, kind, at, present) && Completed(value, kind, at, entryIndex, present);
        }
        finally
        {
            (frame, nodeId, nodeSites, connectionTarget) = (outerFrame, outerNodeId, outerSites, outerTarget);
        }
    }

    private void Enter(JsonElement value, ObjectKind kind)
    {
        if (kind.Role == StoredRole.Connection)
            connectionTarget = value.TryGetProperty("targetNodeId", out var target) && target.ValueKind == JsonValueKind.String ? target.GetString() : null;
        if (kind.Role == StoredRole.Canvas)
        {
            frame = new ReadFrame();
            Frames.Add(frame);
        }
        else if (kind.Role == StoredRole.Node)
        {
            nodeId = value.TryGetProperty("id", out var id) && id.ValueKind == JsonValueKind.String ? id.GetString() : null;
            nodeSites = [];
            frame!.Nodes.Add(nodeSites);
        }
    }

    private bool Members(JsonElement value, ObjectKind kind, string at, HashSet<string> present)
    {
        foreach (var property in value.EnumerateObject())
        {
            var propertyAt = JsonPointer.Append(at, property.Name);
            if (kind.Exact(property.Name) is not { } field)
                return UnlistedKey(kind, property.Name, propertyAt);
            present.Add(field.Key);
            if (!Member(kind, field, property.Value, propertyAt))
                return false;
        }

        return true;
    }

    private bool UnlistedKey(ObjectKind kind, string name, string at) =>
        kind.IgnoringCase(name) is { } variant
            ? Fail(StoredDocumentRules.L5, at, $"a key '{name}' where '{variant.Key}' is meant; keys match exactly")
            : Fail(StoredDocumentRules.UnknownKey, at, $"unlisted key '{name}' on {kind.Name}");

    private bool Member(ObjectKind kind, StoredField field, JsonElement value, string at)
    {
        if (field.RefusedRule is { } refused)
            return Fail(refused, at, field.RefusedDetail ?? "this member is refused");
        return Value(value, field.Kind, field.Nullable, at)
            && DotFreeName(kind, field, value, at)
            && DotFreePassthrough(kind, field, value, at)
            && UniqueNodeId(kind, field, value, at);
    }

    private bool DotFreeName(ObjectKind kind, StoredField field, JsonElement value, string at)
    {
        var named = (kind.Role is StoredRole.Node or StoredRole.DeclaredOutput or StoredRole.PortEntry or StoredRole.Parameter)
            && field.Key == (kind.Role == StoredRole.Node ? "id" : "name");
        if (!named || value.ValueKind != JsonValueKind.String || !value.GetString()!.Contains('.'))
            return true;
        return Fail(StoredDocumentRules.DottedName, at, $"name '{value.GetString()}' contains a dot");
    }

    private bool DotFreePassthrough(ObjectKind kind, StoredField field, JsonElement value, string at)
    {
        if (kind.Role != StoredRole.Node || field.Key != "passthrough" || value.ValueKind != JsonValueKind.Array)
            return true;

        var nameIndex = 0;
        foreach (var name in value.EnumerateArray())
        {
            if (name.ValueKind == JsonValueKind.String && name.GetString()!.Contains('.'))
                return Fail(StoredDocumentRules.DottedName, JsonPointer.Append(at, nameIndex), $"name '{name.GetString()}' contains a dot");
            nameIndex++;
        }

        return true;
    }

    private bool UniqueNodeId(ObjectKind kind, StoredField field, JsonElement value, string at)
    {
        if (kind.Role != StoredRole.Node || field.Key != "id" || value.ValueKind != JsonValueKind.String
            || frame!.NodeIds.Add(value.GetString()!))
            return true;
        return Fail(StoredDocumentRules.DuplicateNodeId, at, $"a second node with id '{value.GetString()}' on this canvas");
    }

    private bool Completed(JsonElement value, ObjectKind kind, string at, int entryIndex, HashSet<string> present)
    {
        if (kind.Fields.FirstOrDefault(f => f.Required && !present.Contains(f.Key)) is { } missing)
            return Fail(StoredDocumentRules.L7, JsonPointer.Append(at, missing.Key), $"{Describe(kind)} with no '{missing.Key}'");
        if (!UniqueEdgeId(value, kind, at))
            return false;

        AddSites(value, kind, at, entryIndex);
        return true;
    }

    private bool UniqueEdgeId(JsonElement value, ObjectKind kind, string at)
    {
        if (kind.Role != StoredRole.Connection || !value.TryGetProperty("id", out var edgeId)
            || edgeId.ValueKind != JsonValueKind.String || frame!.EdgeIds.Add(edgeId.GetString()!))
            return true;
        return Fail(StoredDocumentRules.DuplicateEdgeId, JsonPointer.Append(at, "id"),
            $"a second connection with id '{edgeId.GetString()}' on this canvas");
    }

    private void AddSites(JsonElement value, ObjectKind kind, string at, int entryIndex)
    {
        if (kind.Role is StoredRole.DeclaredOutput or StoredRole.PortEntry or StoredRole.Parameter)
            AddSite(value, kind.Role == StoredRole.DeclaredOutput ? PortTypeNameSite.DeclaredOutput : listSite, entryIndex, at);
        if (kind.Role == StoredRole.Projection && value.TryGetProperty("type", out var type))
        {
            var added = new StoredPortTypeSite(PortTypeNameSite.ProjectionType, prefix + JsonPointer.Append(at, "type"), [.. canvasPath],
                connectionTarget, mapKey ?? "", frame!.Projections.Count, type.GetString(), false);
            Sites.Add(added);
            frame.Projections.Add(added);
        }
    }

    private bool Numbers(JsonElement value, string at)
    {
        switch (value.ValueKind)
        {
            case JsonValueKind.Number:
                return StoredNumber.Refusal(value.GetRawText()) is not { } refusal || Fail(StoredDocumentRules.L7, at, refusal);
            case JsonValueKind.Array:
                var i = 0;
                foreach (var element in value.EnumerateArray())
                {
                    if (!Numbers(element, JsonPointer.Append(at, i++)))
                        return false;
                }

                return true;
            case JsonValueKind.Object:
                foreach (var property in value.EnumerateObject())
                {
                    if (!Numbers(property.Value, JsonPointer.Append(at, property.Name)))
                        return false;
                }

                return true;
            default:
                return true;
        }
    }

    private void AddSite(JsonElement entry, PortTypeNameSite site, int entryIndex, string at)
    {
        var name = entry.TryGetProperty("name", out var n) && n.ValueKind == JsonValueKind.String ? n.GetString()! : "";
        var type = entry.TryGetProperty("type", out var t) && t.ValueKind == JsonValueKind.String ? t.GetString() : null;
        var required = entry.TryGetProperty("isRequired", out var r) && r.ValueKind == JsonValueKind.True;
        var added = new StoredPortTypeSite(
            site, prefix + JsonPointer.Append(at, "type"), [.. canvasPath], nodeId, name, entryIndex, type, required);
        Sites.Add(added);
        nodeSites?.Add(added);
    }

    private bool Fail(string rule, string at, string detail)
    {
        Fault = new StoredDocumentFault(rule, prefix + at, detail, nodeId, [.. canvasPath]);
        return false;
    }

    private static string Describe(JsonElement value) => value.ValueKind switch
    {
        JsonValueKind.Object => "an object",
        JsonValueKind.Array => "an array",
        JsonValueKind.String => "a string",
        JsonValueKind.Number => "a number",
        JsonValueKind.True or JsonValueKind.False => "a boolean",
        _ => "null",
    };

    private static string Describe(StoredKind kind) => kind switch
    {
        ObjectKind o => "a " + o.Name,
        PortTypeKind => "a port type name",
        StringKind => "a string",
        NumberKind => "a number",
        BooleanKind => "true or false",
        EnumKind => "a policy name",
        ChoiceKind choice => choice.Noun,
        AnyKind => "a literal value",
        ArrayKind => "an array",
        _ => "an object",
    };
}
