using System.Collections.Concurrent;

namespace ReeveWorkflow.Core.Expressions;

internal static class ExpressionSyntaxCache
{
    private const int MaxCachedSources = 4096;

    /// <summary>The most source characters the cache holds across all its entries: 2 Mi. With every source at most
    /// <see cref="Abstractions.ExpressionLimits.MaxExpressionLength"/> long, this, not the entry count, is what bounds the
    /// memory a stream of distinct long expressions can pin.</summary>
    internal const long MaxCachedChars = 2L * 1024 * 1024;

    private static readonly ExpressionParseCache ParsedSources = new(MaxCachedSources, MaxCachedChars);

    internal sealed class ExpressionParseCache(int capacity, long maxChars = MaxCachedChars)
    {
        private readonly int _capacity = GuardCapacity(capacity);
        private readonly long _maxChars = maxChars > 0 ? maxChars : throw new ArgumentOutOfRangeException(nameof(maxChars));
        private long _chars;
        private readonly ConcurrentDictionary<string, CachedExpression> _entries = new(StringComparer.Ordinal);
        private readonly object _gate = new();
        private long _clock;

        private static int GuardCapacity(int capacity)
        {
            ArgumentOutOfRangeException.ThrowIfNegativeOrZero(capacity, nameof(capacity));
            return capacity;
        }

        internal int Count => _entries.Count;

        internal long Chars => Interlocked.Read(ref _chars);

        public ExpressionNode GetOrParse(string source)
        {
            if (_entries.TryGetValue(source, out var cached))
            {
                cached.Touch(NextStamp());
                return cached.Node;
            }

            var parsed = ExpressionParser.Parse(source);
            lock (_gate)
            {
                if (_entries.TryGetValue(source, out var existing))
                {
                    existing.Touch(NextStamp());
                    return existing.Node;
                }

                if (source.Length > _maxChars)
                    return parsed;

                if (_entries.Count >= _capacity || _chars + source.Length > _maxChars)
                {
                    var count = _entries.Count;
                    var toEvict = Math.Max(1, count / 8);

                    var stamps = new long[count];
                    var keys = new string[count];
                    int i = 0;
                    foreach (var pair in _entries)
                    {
                        stamps[i] = pair.Value.LastAccess;
                        keys[i] = pair.Key;
                        i++;
                    }

                    Array.Sort(stamps, keys);

                    for (int j = 0; j < count && (j < toEvict || _chars + source.Length > _maxChars); j++)
                    {
                        if (_entries.TryRemove(keys[j], out _))
                            Interlocked.Add(ref _chars, -keys[j].Length);
                    }
                }

                if (_entries.TryAdd(source, new CachedExpression(parsed, NextStamp())))
                    Interlocked.Add(ref _chars, source.Length);
                return parsed;
            }
        }

        private long NextStamp() => Interlocked.Increment(ref _clock);

        private sealed class CachedExpression(ExpressionNode node, long lastAccess)
        {
            private long _lastAccess = lastAccess;

            public ExpressionNode Node { get; } = node;
            public long LastAccess => Volatile.Read(ref _lastAccess);
            public void Touch(long stamp)
            {
                var previous = Volatile.Read(ref _lastAccess);
                while (stamp > previous)
                {
                    var observed = Interlocked.CompareExchange(ref _lastAccess, stamp, previous);
                    if (observed == previous)
                        return;
                    previous = observed;
                }
            }
        }
    }

    internal static ExpressionNode ParseCached(string source)
    {
        return ParsedSources.GetOrParse(source);
    }
}
