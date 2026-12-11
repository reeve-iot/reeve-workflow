using System.Diagnostics.CodeAnalysis;

namespace ReeveWorkflow.Abstractions;

/// <summary>Why a port type name is not a sentence of the grammar (<c>Term ::= Base "?"?</c>,
/// <c>Base ::= Ident | Ident "&lt;" Term "&gt;" | "Map&lt;" Key "," Term "&gt;"</c> (<c>Key</c> is <c>String</c> in any case, and under the declaration grammar also <c>"$" Ident</c>).
/// One member per distinct way to fail, so a reader can act on the fault rather than parse a message.</summary>
public enum PortTypeSyntaxFault
{
    /// <summary>The type field was missing (a JSON property absent, or <c>null</c>).</summary>
    Absent,
    /// <summary>The text was empty.</summary>
    Empty,
    /// <summary>A character the grammar never accepts, anywhere: white space, a control character, non-ASCII,
    /// or punctuation other than <c>&lt; &gt; ?</c>; and a <c>$</c> where a document term is read.</summary>
    IllegalCharacter,
    /// <summary>A type name was expected at this position and none was found (a bare <c>&lt;</c>, <c>&gt;</c>
    /// or <c>?</c>, or the end of the text).</summary>
    ExpectedTypeName,
    /// <summary>The keyword <c>Collection</c> was not followed by <c>&lt;</c>.</summary>
    CollectionWithoutBracket,
    /// <summary>An identifier begins with <c>collection</c> in any ASCII case but is not exactly
    /// <c>Collection&lt;</c>. The reserved prefix keeps a concatenated spelling such as <c>CollectionInt</c>
    /// from silently reading as an atom.</summary>
    ReservedCollectionPrefix,
    /// <summary>The text ended before every open <c>Name&lt;</c> found its closing <c>&gt;</c>.</summary>
    MissingClose,
    /// <summary>A <c>&lt;</c> appeared where only a closing <c>&gt;</c> or the end of text was expected.</summary>
    UnexpectedOpen,
    /// <summary>A <c>&gt;</c> appeared with no open bracket left to close.</summary>
    UnexpectedClose,
    /// <summary>A second <c>?</c> directly after one: <c>Int??</c>. A level is nullable once.</summary>
    DoubleNullable,
    /// <summary>The keyword <c>Map</c> was not followed by <c>&lt;</c>.</summary>
    MapWithoutBracket,
    /// <summary>The first argument of <c>Map</c> is not the atom <c>String</c>: another name, a nullable
    /// <c>String?</c>, a constructor, or a type parameter. Reported as <c>port-type-map-key</c>.</summary>
    MapKey,
    /// <summary>The key of <c>Map</c> was not followed by a comma and a value: <c>Map&lt;String&gt;</c>.</summary>
    MapWithoutValue
}

/// <summary>A port type name's syntax error: the fault, the position it was found at, the whole raw text, and
/// an optional hint the message folds in — the spelling to write, or which character class was illegal.</summary>
public sealed record PortTypeSyntaxError(PortTypeSyntaxFault Fault, int Position, string Text, string? Hint)
{
    /// <summary>A message a diagnostic or an exception can surface as-is.</summary>
    public string Message => Hint is null
        ? $"'{Text}' is not a port type name: {Describe(Fault)} at {Position}."
        : $"'{Text}' is not a port type name: {Describe(Fault)} at {Position}. {Hint}.";

    private static string Describe(PortTypeSyntaxFault fault) => fault switch
    {
        PortTypeSyntaxFault.Absent => "the type is missing",
        PortTypeSyntaxFault.Empty => "the type is blank",
        PortTypeSyntaxFault.IllegalCharacter => "an illegal character",
        PortTypeSyntaxFault.ExpectedTypeName => "a type name was expected",
        PortTypeSyntaxFault.CollectionWithoutBracket => "Collection needs a bracketed element",
        PortTypeSyntaxFault.ReservedCollectionPrefix => "names starting with 'collection' are reserved",
        PortTypeSyntaxFault.MissingClose => "a closing '>' was expected",
        PortTypeSyntaxFault.UnexpectedOpen => "an unexpected '<'",
        PortTypeSyntaxFault.UnexpectedClose => "an unexpected '>'",
        PortTypeSyntaxFault.DoubleNullable => "a second '?' after '?'",
        PortTypeSyntaxFault.MapWithoutBracket => "Map needs a bracketed key and value",
        PortTypeSyntaxFault.MapKey => "the key of a Map must be String",
        PortTypeSyntaxFault.MapWithoutValue => "a ',' and the value type were expected after the key",
        _ => fault.ToString()
    };
}

/// <summary>Thrown by <see cref="PortValueType.Of"/> for a name that is not a sentence of the grammar. An
/// <see cref="ArgumentException"/>, so an existing <c>catch (ArgumentException)</c> site still catches it.</summary>
public sealed class PortTypeSyntaxException(PortTypeSyntaxError error) : ArgumentException(error.Message, "name")
{
    public PortTypeSyntaxError Error { get; } = error;
}

internal static class PortTypeGrammar
{
    public const string Keyword = "Collection";
    public const string BracketPrefix = Keyword + "<";
    public const string MapKeyword = "Map";

    public static bool TryParse(string? text, [NotNullWhen(false)] out PortTypeSyntaxError? error) =>
        TryParse(text, PortTermGrammar.Document, build: false, out _, out error);

    public static bool TryParse(
        string? text, PortTermGrammar grammar, bool build, out PortTerm? term,
        [NotNullWhen(false)] out PortTypeSyntaxError? error)
    {
        term = null;
        if (text is null) { error = new(PortTypeSyntaxFault.Absent, 0, "", null); return false; }
        if (text.Length == 0) { error = new(PortTypeSyntaxFault.Empty, 0, text, null); return false; }

        var scan = new Scan(text, grammar == PortTermGrammar.Declaration, build);
        if (!scan.ReadHeads() || !scan.ReadTails())
        {
            error = scan.Error!;
            return false;
        }

        error = null;
        if (build)
            term = scan.Build();
        return true;
    }

    private sealed class Scan(string text, bool declaration, bool build)
    {
        private readonly List<(string Name, string? Key)>? heads = build ? [] : null;
        private List<bool>? nullable;
        private int depth;
        private int at;
        private int leafStart;
        private int leafEnd;
        private bool parameter;

        public PortTypeSyntaxError? Error { get; private set; }

        public bool ReadHeads()
        {
            while (true)
            {
                if (!ReadHead(out var leaf))
                    return false;
                if (leaf)
                    return true;
            }
        }

        public bool ReadTails()
        {
            nullable = build ? new List<bool>(depth + 1) : null;
            if (!ReadNullable())
                return false;
            for (var k = 0; k < depth; k++)
            {
                if (!ReadClose())
                    return false;
            }
            return at == text.Length || Fail(Unexpected(at));
        }

        public PortTerm Build()
        {
            var node = PortTerm.Built(
                parameter ? PortTermKind.Parameter : PortTermKind.Atom, text[leafStart..leafEnd], null, nullable![0]);
            for (var k = 0; k < depth; k++)
            {
                var (head, key) = heads![depth - 1 - k];
                IReadOnlyList<PortTerm> arguments = key is null
                    ? [node]
                    : [PortTerm.Built(PortTermKind.Atom, key, null, false), node];
                node = PortTerm.Built(PortTermKind.Constructor, head, arguments, nullable[k + 1]);
            }
            return node;
        }

        private bool ReadHead(out bool leaf)
        {
            leaf = false;
            if (AtTypeNameStop(at))
                return Fail(PortTypeSyntaxFault.ExpectedTypeName, at);
            if (text[at] == '$' && !ReadParameterMark())
                return false;
            if (!IsIdentStart(text[at]))
                return Fail(IllegalChar(text[at], at));
            var end = SkipIdentParts(at + 1);
            if (end < text.Length && text[end] is not ('<' or '>' or '?'))
                return Fail(IllegalChar(text[end], end));
            return parameter ? ReadParameterLeaf(end, out leaf) : ReadNamedHead(end, out leaf);
        }

        private bool ReadParameterMark()
        {
            if (!declaration)
                return Fail(IllegalChar('$', at));
            parameter = true;
            at++;
            return !AtTypeNameStop(at) || Fail(PortTypeSyntaxFault.ExpectedTypeName, at);
        }

        private bool ReadParameterLeaf(int end, out bool leaf)
        {
            leaf = false;
            if (end < text.Length && text[end] == '<')
                return Fail(PortTypeSyntaxFault.UnexpectedOpen, end);
            return EndLeaf(end, out leaf);
        }

        private bool ReadNamedHead(int end, out bool leaf)
        {
            leaf = false;
            var ident = text.AsSpan(at, end - at);
            if (ident.Equals(Keyword, StringComparison.Ordinal))
            {
                if (!OpensBracket(end))
                    return Fail(PortTypeSyntaxFault.CollectionWithoutBracket, at, "write Collection<T> with the type of its elements");
            }
            else if (ident.StartsWith(Keyword, StringComparison.OrdinalIgnoreCase))
            {
                return Fail(PortTypeSyntaxFault.ReservedCollectionPrefix, at, "write Collection<T> with the type of its elements");
            }
            else if (ident.Equals(MapKeyword, StringComparison.Ordinal))
            {
                return ReadMapHead(end);
            }
            if (!OpensBracket(end))
                return EndLeaf(end, out leaf);
            Open(ident.ToString(), null);
            at = end + 1;
            return true;
        }

        private bool ReadMapHead(int end)
        {
            if (!OpensBracket(end))
                return Fail(PortTypeSyntaxFault.MapWithoutBracket, at, "write Map<String,V> with the type of its values");
            if (!ReadMapKey(end + 1, out var key, out var keyEnd))
                return false;
            Open(MapKeyword, key);
            at = keyEnd;
            return true;
        }

        private bool ReadClose()
        {
            if (at >= text.Length)
                return Fail(PortTypeSyntaxFault.MissingClose, at);
            if (text[at] != '>')
                return Fail(Unexpected(at));
            at++;
            return ReadNullable();
        }

        private bool EndLeaf(int end, out bool leaf)
        {
            leaf = true;
            leafStart = at;
            leafEnd = end;
            at = end;
            return true;
        }

        private void Open(string head, string? key)
        {
            depth++;
            heads?.Add((head, key));
        }

        private bool OpensBracket(int end) => end < text.Length && text[end] == '<';

        private bool AtTypeNameStop(int position) => position >= text.Length || text[position] is '<' or '>' or '?';

        private PortTypeSyntaxError Unexpected(int position) => text[position] switch
        {
            '>' => new(PortTypeSyntaxFault.UnexpectedClose, position, text, null),
            '<' => new(PortTypeSyntaxFault.UnexpectedOpen, position, text, null),
            var c => IllegalChar(c, position)
        };

        private bool ReadMapKey(int start, out string key, out int next)
        {
            key = "";
            next = start;
            if (MapKeyStartFault(start) is { } startFault)
                return Fail(startFault);
            var end = SkipIdentParts(start + 1);
            if (MapKeyEndFault(start, end) is { } endFault)
                return Fail(endFault);
            key = text[start..end];
            next = end + 1;
            return true;
        }

        private PortTypeSyntaxError? MapKeyStartFault(int start)
        {
            if (AtTypeNameStop(start))
                return new(PortTypeSyntaxFault.ExpectedTypeName, start, text, null);
            if (text[start] == '$')
                return declaration ? new(PortTypeSyntaxFault.MapKey, start, text, null) : IllegalChar('$', start);
            return IsIdentStart(text[start]) ? null : IllegalChar(text[start], start);
        }

        private PortTypeSyntaxError? MapKeyEndFault(int start, int end)
        {
            if (end < text.Length && text[end] is not ('<' or '>' or '?' or ','))
                return IllegalChar(text[end], end);
            if (!text.AsSpan(start, end - start).Equals("String", StringComparison.OrdinalIgnoreCase)
                || end < text.Length && text[end] is '<' or '?')
                return new(PortTypeSyntaxFault.MapKey, start, text, null);
            if (end >= text.Length || text[end] == '>')
                return new(PortTypeSyntaxFault.MapWithoutValue, end, text, null);
            return null;
        }

        private int SkipIdentParts(int from)
        {
            while (from < text.Length && IsIdentPart(text[from]))
                from++;
            return from;
        }

        private bool ReadNullable()
        {
            var question = at < text.Length && text[at] == '?';
            if (question)
            {
                at++;
                if (at < text.Length && text[at] == '?')
                    return Fail(PortTypeSyntaxFault.DoubleNullable, at);
            }

            nullable?.Add(question);
            return true;
        }

        private PortTypeSyntaxError IllegalChar(char c, int position) => new(
            PortTypeSyntaxFault.IllegalCharacter, position, text, IllegalCharacterHint(c));

        private static string IllegalCharacterHint(char c)
        {
            if (char.IsWhiteSpace(c))
                return "white space";
            if (char.IsControl(c))
                return "a control character";
            return char.IsSurrogate(c) || c > 0x7e ? "a non-ASCII character" : $"'{c}'";
        }

        private bool Fail(PortTypeSyntaxFault fault, int position, string? hint = null) =>
            Fail(new PortTypeSyntaxError(fault, position, text, hint));

        private bool Fail(PortTypeSyntaxError error)
        {
            Error = error;
            return false;
        }
    }

    public static bool IsAtom(string text) =>
        IsIdentifier(text) && !text.StartsWith(Keyword, StringComparison.OrdinalIgnoreCase)
        && !text.Equals(MapKeyword, StringComparison.Ordinal);

    public static bool IsIdentifier(string text)
    {
        if (text.Length == 0 || !IsIdentStart(text[0]))
            return false;
        for (var k = 1; k < text.Length; k++)
            if (!IsIdentPart(text[k]))
                return false;
        return true;
    }

    private static bool IsIdentStart(char c) => c is (>= 'A' and <= 'Z') or (>= 'a' and <= 'z') or '_';

    private static bool IsIdentPart(char c) => IsIdentStart(c) || c is >= '0' and <= '9';
}
