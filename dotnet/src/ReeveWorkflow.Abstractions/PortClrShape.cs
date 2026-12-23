using System.Collections;
using System.Collections.Concurrent;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;

namespace ReeveWorkflow.Abstractions;

internal abstract class PortClrShape
{
    private static readonly ConcurrentDictionary<Type, PortClrShape> References = new();
    private static readonly ConcurrentDictionary<Type, PortClrShape> Composed = new();

    private static readonly Dictionary<Type, PortClrShape> Library = new()
    {
        [typeof(string)] = new ReferenceShape<string>(),
        [typeof(double)] = new ValueShape<double>(),
        [typeof(long)] = new ValueShape<long>(),
        [typeof(bool)] = new ValueShape<bool>(),
        [typeof(DateTimeOffset)] = new ValueShape<DateTimeOffset>(),
        [typeof(JsonElement)] = new ValueShape<JsonElement>(),
    };

    private PortClrShape? collection;
    private PortClrShape? map;

    internal abstract Type Type { get; }

    internal abstract PortClrShape Lifted { get; }

    internal PortClrShape Collection => collection ??= OfReference(CollectionType);

    internal PortClrShape Map => map ??= OfReference(MapType);

    private protected abstract Type CollectionType { get; }

    private protected abstract Type MapType { get; }

    internal abstract IList NewList();

    internal abstract IEnumerable NewMap(List<KeyValuePair<string, object?>> entries);

    internal abstract bool TryEntries(object value, [NotNullWhen(true)] out IEnumerable<KeyValuePair<string, object?>>? entries);

    internal abstract JsonTypeInfo WrittenBy(ClosedPortType owner, JsonSerializerOptions options);

    internal static void Know<T>() where T : struct
    {
        if (!Library.ContainsKey(typeof(T)))
            Composed.TryAdd(typeof(T), new ValueShape<T>());
    }

    internal static PortClrShape? Of(Type type)
    {
        if (Library.TryGetValue(type, out var library))
            return library;
        if (!type.IsValueType)
            return OfReference(type);
        if (Nullable.GetUnderlyingType(type) is { } underlying)
            return Of(underlying)?.Lifted;
        return Composed.TryGetValue(type, out var composed) ? composed : Compose(type);
    }

    internal static bool CanCompose(Type type)
    {
        var core = Nullable.GetUnderlyingType(type) ?? type;
        return !core.IsValueType || Library.ContainsKey(core) || Composed.ContainsKey(core) || RuntimeFeature.IsDynamicCodeSupported;
    }

    [UnconditionalSuppressMessage("Trimming", "IL2071", Justification =
        "The requirement comes only from the struct constraint's implied new(); ValueShape<T> never constructs a T, and a value type's default needs no constructor metadata.")]
    private static PortClrShape? Compose(Type type)
    {
        if (!RuntimeFeature.IsDynamicCodeSupported || type.ContainsGenericParameters || type.IsByRefLike)
            return null;
        var shape = (PortClrShape)Activator.CreateInstance(typeof(ValueShape<>).MakeGenericType(type))!;
        return Composed.GetOrAdd(type, shape);
    }

    private static PortClrShape OfReference(Type type) =>
        References.TryGetValue(type, out var known)
            ? known
            : References.GetOrAdd(type, (PortClrShape)Activator.CreateInstance(typeof(ReferenceShape<>).MakeGenericType(type))!);

    private abstract class Shape<T> : PortClrShape
    {
        internal override Type Type => typeof(T);

        private protected override Type CollectionType => typeof(IReadOnlyList<T>);

        private protected override Type MapType => typeof(IReadOnlyDictionary<string, T>);

        internal override IList NewList() => new List<T>();

        internal override IEnumerable NewMap(List<KeyValuePair<string, object?>> entries)
        {
            var built = new KeyValuePair<string, T>[entries.Count];
            var positions = new Dictionary<string, int>(entries.Count, StringComparer.Ordinal);
            for (var i = 0; i < built.Length; i++)
            {
                built[i] = new(entries[i].Key, (T)entries[i].Value!);
                positions[entries[i].Key] = i;
            }

            return new MapValue<T>(built, positions);
        }

        internal override bool TryEntries(object value, [NotNullWhen(true)] out IEnumerable<KeyValuePair<string, object?>>? entries)
        {
            entries = value switch
            {
                IPortMap map => map.Entries,
                IReadOnlyDictionary<string, T> typed => Entries(typed),
                _ => null,
            };
            return entries is not null;
        }

        internal override JsonTypeInfo WrittenBy(ClosedPortType owner, JsonSerializerOptions options) =>
            JsonMetadataServices.CreateValueInfo<T>(options, new TermConverter(owner));

        private static IEnumerable<KeyValuePair<string, object?>> Entries(IReadOnlyDictionary<string, T> map)
        {
            foreach (var entry in map)
                yield return new KeyValuePair<string, object?>(entry.Key, entry.Value);
        }

        private sealed class TermConverter(ClosedPortType owner) : JsonConverter<T>
        {
            public override bool HandleNull => true;

            public override T Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
            {
                using var document = JsonDocument.ParseValue(ref reader);
                return owner.TryFromJson(document.RootElement, out var value, out var reason)
                    ? (T)value!
                    : throw new JsonException($"A persisted value does not read as '{owner.Term}': {reason}.");
            }

            public override void Write(Utf8JsonWriter writer, T value, JsonSerializerOptions options)
            {
                if (value is null)
                    writer.WriteNullValue();
                else
                    owner.WriteTo(writer, value);
            }
        }
    }

    private sealed class ReferenceShape<T> : Shape<T> where T : class
    {
        internal override PortClrShape Lifted => this;
    }

    private sealed class ValueShape<T> : Shape<T> where T : struct
    {
        private PortClrShape? lifted;

        internal override PortClrShape Lifted => lifted ??= new NullableShape<T>();
    }

    private sealed class NullableShape<T> : Shape<T?> where T : struct
    {
        internal override PortClrShape Lifted => this;
    }
}

internal interface IPortMap
{
    Type EntryType { get; }

    Type ValueType { get; }

    IEnumerable<KeyValuePair<string, object?>> Entries { get; }
}
