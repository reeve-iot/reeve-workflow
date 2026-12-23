using System.Collections;
using System.Diagnostics.CodeAnalysis;

namespace ReeveWorkflow.Abstractions;

internal static class PortMaps
{
    internal static bool TryEntries(object? value, [NotNullWhen(true)] out IEnumerable<KeyValuePair<string, object?>>? entries)
    {
        entries = value switch
        {
            null or string => null,
            IPortMap map => map.Entries,
            IReadOnlyDictionary<string, object?> members => members,
            IDictionary<string, object?> members => members,
            IDictionary members when KeysAreText(members) => Entries(members),
            _ => null,
        };
        return entries is not null;
    }

    internal static bool TryEntries(
        object? value, ClosedPortType valueType, [NotNullWhen(true)] out IEnumerable<KeyValuePair<string, object?>>? entries)
    {
        entries = null;
        return value is not (null or string) && (valueType.Shape.TryEntries(value, out entries) || TryEntries(value, out entries));
    }

    internal static bool IsMap(object? value) => TryEntries(value, out _);

    private static bool KeysAreText(IDictionary members)
    {
        foreach (var key in members.Keys)
        {
            if (key is not string)
                return false;
        }

        return true;
    }

    private static IEnumerable<KeyValuePair<string, object?>> Entries(IDictionary members)
    {
        var entry = members.GetEnumerator();
        while (entry.MoveNext())
            yield return new KeyValuePair<string, object?>((string)entry.Key, entry.Value);
    }
}

internal sealed class MapValue<T> : IReadOnlyDictionary<string, T>, IPortMap
{
    private readonly KeyValuePair<string, T>[] entries;
    private readonly Dictionary<string, int> positions;

    internal MapValue(KeyValuePair<string, T>[] entries, Dictionary<string, int> positions)
    {
        this.entries = entries;
        this.positions = positions;
    }

    public Type EntryType => typeof(KeyValuePair<string, T>);

    public Type ValueType => typeof(T);

    public T this[string key] => positions.TryGetValue(key, out var at) ? entries[at].Value : throw new KeyNotFoundException();

    public IEnumerable<string> Keys => entries.Select(e => e.Key);

    public IEnumerable<T> Values => entries.Select(e => e.Value);

    public int Count => entries.Length;

    public bool ContainsKey(string key) => positions.ContainsKey(key);

    public bool TryGetValue(string key, [MaybeNullWhen(false)] out T value)
    {
        if (positions.TryGetValue(key, out var at))
        {
            value = entries[at].Value;
            return true;
        }

        value = default;
        return false;
    }

    public IEnumerable<KeyValuePair<string, object?>> Entries => entries.Select(e => new KeyValuePair<string, object?>(e.Key, e.Value));

    public IEnumerator<KeyValuePair<string, T>> GetEnumerator() => ((IEnumerable<KeyValuePair<string, T>>)entries).GetEnumerator();

    System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => GetEnumerator();
}
