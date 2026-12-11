using System.Text;
using System.Text.Json;
using ReeveWorkflow.Core.Model;

namespace ReeveWorkflow.Core.Compilation;

internal static class JsonTextSplice
{
    public static string Encode(string value) => JsonSerializer.Serialize(value, CoreJson.Relaxed.GetTypeInfo<string>());

    public static string Apply(string text, IReadOnlyDictionary<string, string> renames, IReadOnlyDictionary<string, string> strings)
    {
        if (renames.Count == 0 && strings.Count == 0)
            return text;

        var bytes = Encoding.UTF8.GetBytes(text);
        var reader = new Utf8JsonReader(bytes, new JsonReaderOptions { MaxDepth = StoredDocumentLexer.MaxNesting });
        var respelling = new Respelling(bytes, renames, strings);
        while (reader.Read())
            respelling.Token(ref reader);

        return respelling.Finish();
    }

    public static string Edit(string text, IReadOnlyCollection<string> removals, IReadOnlyCollection<PropertySet> sets)
    {
        if (removals.Count == 0 && sets.Count == 0)
            return text;

        var bytes = Encoding.UTF8.GetBytes(text);
        var objects = Objects(bytes);
        var edits = new List<(int Start, int End, string With)>();
        var removed = Removed(objects, removals);
        var added = Added(objects, sets, edits);
        foreach (var pointer in removed.Keys.Concat(added.Keys).Distinct())
            Rewrite(objects[pointer], removed.GetValueOrDefault(pointer) ?? [], string.Join(",", added.GetValueOrDefault(pointer) ?? []), edits);

        return Splice(bytes, edits);
    }

    public sealed record PropertySet(string Object, string Key, string RawValue);

    private sealed class Respelling(byte[] bytes, IReadOnlyDictionary<string, string> renames, IReadOnlyDictionary<string, string> strings)
    {
        private readonly List<byte> output = new(bytes.Length + 64);
        private readonly List<(bool IsArray, string Pointer, int Index, string? Key)> stack = [];
        private int copied;

        public void Token(ref Utf8JsonReader reader)
        {
            switch (reader.TokenType)
            {
                case JsonTokenType.StartObject or JsonTokenType.StartArray:
                    stack.Add((reader.TokenType == JsonTokenType.StartArray, ValuePointer(), 0, null));
                    break;
                case JsonTokenType.EndObject or JsonTokenType.EndArray:
                    stack.RemoveAt(stack.Count - 1);
                    AfterValue();
                    break;
                case JsonTokenType.PropertyName:
                    PropertyName(ref reader);
                    break;
                case JsonTokenType.String:
                    ReplaceValue(ref reader, reader.ValueSpan.Length + 2);
                    break;
                case JsonTokenType.Number:
                    ReplaceValue(ref reader, reader.ValueSpan.Length);
                    break;
                default:
                    AfterValue();
                    break;
            }
        }

        public string Finish()
        {
            output.AddRange(bytes.AsSpan(copied));
            return Encoding.UTF8.GetString(output.ToArray());
        }

        private void PropertyName(ref Utf8JsonReader reader)
        {
            var key = reader.GetString()!;
            stack[^1] = stack[^1] with { Key = key };
            if (renames.TryGetValue(JsonPointer.Append(stack[^1].Pointer, key), out var renamed))
                Replace(reader.TokenStartIndex, reader.ValueSpan.Length + 2, Encode(renamed));
        }

        private void ReplaceValue(ref Utf8JsonReader reader, int length)
        {
            if (strings.TryGetValue(ValuePointer(), out var replaced))
                Replace(reader.TokenStartIndex, length, Encode(replaced));
            AfterValue();
        }

        private void Replace(long start, int length, string replacement)
        {
            output.AddRange(bytes.AsSpan(copied, (int)start - copied));
            output.AddRange(Encoding.UTF8.GetBytes(replacement));
            copied = (int)start + length;
        }

        private string ValuePointer()
        {
            if (stack.Count == 0)
                return "";
            var top = stack[^1];
            return top.IsArray ? JsonPointer.Append(top.Pointer, top.Index) : JsonPointer.Append(top.Pointer, top.Key!);
        }

        private void AfterValue()
        {
            if (stack.Count > 0 && stack[^1].IsArray)
                stack[^1] = stack[^1] with { Index = stack[^1].Index + 1 };
        }
    }

    private static Dictionary<string, HashSet<int>> Removed(Dictionary<string, ObjectSpans> objects, IReadOnlyCollection<string> removals)
    {
        var removed = new Dictionary<string, HashSet<int>>();
        foreach (var pointer in removals)
        {
            var (owner, key) = Split(pointer);
            var i = objects[owner].Members.FindIndex(m => m.Key == key);
            if (i < 0)
                throw new InvalidOperationException($"No property at {pointer}.");
            if (!removed.TryGetValue(owner, out var indexes))
                removed[owner] = indexes = [];
            indexes.Add(i);
        }

        return removed;
    }

    private static Dictionary<string, List<string>> Added(
        Dictionary<string, ObjectSpans> objects, IReadOnlyCollection<PropertySet> sets, List<(int Start, int End, string With)> edits)
    {
        var added = new Dictionary<string, List<string>>();
        foreach (var set in sets)
        {
            var owner = objects[set.Object];
            var member = owner.Members.Find(m => m.Key == set.Key);
            if (member is not null)
                edits.Add((member.ValueStart, member.End, set.RawValue));
            else if (added.TryGetValue(set.Object, out var list))
                list.Add(Encode(set.Key) + ":" + set.RawValue);
            else
                added[set.Object] = [Encode(set.Key) + ":" + set.RawValue];
        }

        return added;
    }

    private static void Rewrite(ObjectSpans spans, HashSet<int> gone, string insert, List<(int Start, int End, string With)> edits)
    {
        var members = spans.Members;
        var lastKept = Enumerable.Range(0, members.Count).LastOrDefault(i => !gone.Contains(i), -1);
        if (lastKept < 0)
        {
            var (from, to) = members.Count > 0 ? (members[0].Start, members[^1].End) : (spans.Close, spans.Close);
            edits.Add((from, to, insert));
            return;
        }

        if (insert.Length > 0)
            edits.Add((members[lastKept].End, members[lastKept].End, "," + insert));
        RemoveRuns(members, gone, edits);
    }

    private static void RemoveRuns(List<Member> members, HashSet<int> gone, List<(int Start, int End, string With)> edits)
    {
        for (var i = 0; i < members.Count; i++)
        {
            if (!gone.Contains(i) || (i > 0 && gone.Contains(i - 1)))
                continue;
            var runEnd = i;
            while (runEnd + 1 < members.Count && gone.Contains(runEnd + 1))
                runEnd++;
            edits.Add(runEnd + 1 < members.Count ? (members[i].Start, members[runEnd + 1].Start, "") : (members[i - 1].End, members[runEnd].End, ""));
        }
    }

    private static string Splice(byte[] bytes, List<(int Start, int End, string With)> edits)
    {
        var output = new List<byte>(bytes.Length + 64);
        var copied = 0;
        foreach (var (start, end, with) in edits.OrderBy(e => e.Start).ThenBy(e => e.End))
        {
            if (start < copied)
                throw new InvalidOperationException("Two edits overlap.");
            output.AddRange(bytes.AsSpan(copied, start - copied));
            output.AddRange(Encoding.UTF8.GetBytes(with));
            copied = end;
        }

        output.AddRange(bytes.AsSpan(copied));
        return Encoding.UTF8.GetString(output.ToArray());
    }

    private sealed class Member(string key, int start)
    {
        public string Key { get; } = key;
        public int Start { get; } = start;
        public int ValueStart { get; set; } = -1;
        public int End { get; set; }
    }

    private sealed class ObjectSpans
    {
        public List<Member> Members { get; } = [];
        public int Close { get; set; }
    }

    private static (string Owner, string Key) Split(string pointer)
    {
        var slash = pointer.LastIndexOf('/');
        return (pointer[..slash], pointer[(slash + 1)..].Replace("~1", "/", StringComparison.Ordinal).Replace("~0", "~", StringComparison.Ordinal));
    }

    private static Dictionary<string, ObjectSpans> Objects(byte[] bytes)
    {
        var reader = new Utf8JsonReader(bytes, new JsonReaderOptions { MaxDepth = StoredDocumentLexer.MaxNesting });
        var index = new ObjectIndex();
        while (reader.Read())
            index.Token(ref reader);

        return index.ByPointer;
    }

    private sealed class ObjectIndex
    {
        private readonly List<(bool IsArray, string Pointer, int Index, Member? Last)> stack = [];

        public Dictionary<string, ObjectSpans> ByPointer { get; } = new(StringComparer.Ordinal);

        public void Token(ref Utf8JsonReader reader)
        {
            switch (reader.TokenType)
            {
                case JsonTokenType.StartObject or JsonTokenType.StartArray:
                    Open(ref reader);
                    break;
                case JsonTokenType.EndObject or JsonTokenType.EndArray:
                    Close(ref reader);
                    break;
                case JsonTokenType.PropertyName:
                    PropertyName(ref reader);
                    break;
                default:
                    BeginValue((int)reader.TokenStartIndex);
                    EndValue((int)reader.BytesConsumed);
                    break;
            }
        }

        private void Open(ref Utf8JsonReader reader)
        {
            var pointer = BeginValue((int)reader.TokenStartIndex);
            if (reader.TokenType == JsonTokenType.StartObject)
                ByPointer[pointer] = new ObjectSpans();
            stack.Add((reader.TokenType == JsonTokenType.StartArray, pointer, 0, null));
        }

        private void Close(ref Utf8JsonReader reader)
        {
            if (reader.TokenType == JsonTokenType.EndObject)
                ByPointer[stack[^1].Pointer].Close = (int)reader.TokenStartIndex;
            stack.RemoveAt(stack.Count - 1);
            EndValue((int)reader.BytesConsumed);
        }

        private void PropertyName(ref Utf8JsonReader reader)
        {
            var member = new Member(reader.GetString()!, (int)reader.TokenStartIndex);
            ByPointer[stack[^1].Pointer].Members.Add(member);
            stack[^1] = stack[^1] with { Last = member };
        }

        private string BeginValue(int start)
        {
            if (stack.Count == 0)
                return "";
            var top = stack[^1];
            if (top.IsArray)
                return JsonPointer.Append(top.Pointer, top.Index);
            top.Last!.ValueStart = start;
            return JsonPointer.Append(top.Pointer, top.Last.Key);
        }

        private void EndValue(int end)
        {
            if (stack.Count == 0)
                return;
            if (stack[^1].IsArray)
                stack[^1] = stack[^1] with { Index = stack[^1].Index + 1 };
            else
                stack[^1].Last!.End = end;
        }
    }
}
