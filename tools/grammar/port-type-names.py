#!/usr/bin/env python3
import itertools
import re
import sys

PATH = 'contracts/port-type-names.tsv'
MARKER = '# Nullable and constructor grammar rows'
RESERVED_MARKER = '# Rows for the names Any and Float'
BUILTIN_CANONICAL = {'string': 'String', 'number': 'Number', 'int': 'Int', 'boolean': 'Boolean', 'bool': 'Boolean',
                     'datetime': 'DateTime', 'json': 'Json'}
RESERVED = {'any': 'Any', 'float': 'Float'}
COLLECTION_OPEN = 'Collection<'
FAULT_AT = '%s@%s'
FIELDS = ("# fields: name; 'term' depth element canonical-under-Builtin, or 'syntax' Fault position. "
          "A kind prefixed 'map:' is a row of the Map<String,V> term: "
          "both readers grade it as the row of the kind after the prefix.")
sys.setrecursionlimit(20000)


class Fault(Exception):
    def __init__(self, fault, position):
        self.fault, self.position = fault, position


def ident_start(c):
    return 'A' <= c <= 'Z' or 'a' <= c <= 'z' or c == '_'


def ident_part(c):
    return ident_start(c) or '0' <= c <= '9'


class Reader:
    def __init__(self, text, declaration):
        self.text = text
        self.n = len(text)
        self.declaration = declaration

    def opens_at(self, i):
        return i < self.n and self.text[i] == '<'

    def stops_at(self, i):
        return i >= self.n or self.text[i] in '<>?'

    def ident_end(self, i, follow):
        j = i + 1
        while j < self.n and ident_part(self.text[j]):
            j += 1
        if j < self.n and self.text[j] not in follow:
            raise Fault('IllegalCharacter', j)
        return j

    def ident(self, i):
        if i >= self.n or not ident_start(self.text[i]):
            raise Fault('IllegalCharacter', i)
        j = self.ident_end(i, '<>?')
        return self.text[i:j], j

    def nullable(self, i):
        if i < self.n and self.text[i] == '?':
            if i + 1 < self.n and self.text[i + 1] == '?':
                raise Fault('DoubleNullable', i + 1)
            return True, i + 1
        return False, i

    def map_key(self, i):
        if self.stops_at(i):
            raise Fault('ExpectedTypeName', i)
        if self.text[i] == '$':
            raise Fault('MapKey' if self.declaration else 'IllegalCharacter', i)
        if not ident_start(self.text[i]):
            raise Fault('IllegalCharacter', i)
        j = self.ident_end(i, '<>?,')
        if self.text[i:j].lower() != 'string' or (j < self.n and self.text[j] in '<?'):
            raise Fault('MapKey', i)
        if j >= self.n or self.text[j] == '>':
            raise Fault('MapWithoutValue', j)
        return self.text[i:j], j + 1

    def parameter(self, i):
        if not self.declaration:
            raise Fault('IllegalCharacter', i)
        i += 1
        if self.stops_at(i):
            raise Fault('ExpectedTypeName', i)
        name, j = self.ident(i)
        if self.opens_at(j):
            raise Fault('UnexpectedOpen', j)
        return ('$' + name, None, None), j

    def constructor(self, name, key, start):
        argument, k = self.term(start)
        if k >= self.n:
            raise Fault('MissingClose', k)
        if self.text[k] != '>':
            raise Fault('UnexpectedOpen' if self.text[k] == '<' else 'IllegalCharacter', k)
        return (name, argument, key), k + 1

    def base(self, i):
        if self.stops_at(i):
            raise Fault('ExpectedTypeName', i)
        if self.text[i] == '$':
            return self.parameter(i)
        name, j = self.ident(i)
        if name == 'Collection' and not self.opens_at(j):
            raise Fault('CollectionWithoutBracket', i)
        if name != 'Collection' and name.lower().startswith('collection'):
            raise Fault('ReservedCollectionPrefix', i)
        key, start = None, j + 1
        if name == 'Map':
            if not self.opens_at(j):
                raise Fault('MapWithoutBracket', i)
            key, start = self.map_key(j + 1)
        if self.opens_at(j):
            return self.constructor(name, key, start)
        return (name, None, None), j

    def term(self, i):
        (name, argument, key), j = self.base(i)
        question, k = self.nullable(j)
        return (question, name, argument, key), k


TRAILING_FAULTS = {'>': 'UnexpectedClose', '<': 'UnexpectedOpen'}


def shape(t):
    question, name, argument, key = t
    return ('?' if question else '') + name + (
        '' if argument is None else '(' + ('' if key is None else key + ',') + shape(argument) + ')')


def parse(text, declaration=False):
    if text == '':
        return ('err', 'Empty', 0)
    reader = Reader(text, declaration)
    try:
        root, end = reader.term(0)
        if end != len(text):
            raise Fault(TRAILING_FAULTS.get(text[end], 'IllegalCharacter'), end)
    except Fault as f:
        return ('err', f.fault, f.position)
    return ('ok', shape(root), None)


def reserved_name(text):
    parsed = parse(text)
    if parsed[0] != 'ok':
        return None
    for token in re.findall(r'[A-Za-z_]\w*', parsed[1], re.ASCII):
        if token != 'Collection' and token.lower() in RESERVED:
            return RESERVED[token.lower()]
    return '-'


def canonical_of(depth, element):
    atom = BUILTIN_CANONICAL.get(element.lower(), element)
    return COLLECTION_OPEN * depth + atom + '>' * depth


def element_of(name, depth):
    return name[len(COLLECTION_OPEN) * depth:len(name) - depth]


def unescape(field):
    return re.sub(r'\\u([0-9a-fA-F]{4})', lambda m: chr(int(m.group(1), 16)), field)


def escape(text):
    return ''.join('\\u%04x' % ord(c) if ord(c) < 0x20 or ord(c) > 0x7e or c in '\\|,\t' else c for c in text)


TOKENS = ['Int', COLLECTION_OPEN, 'Gauge<', '>', '?', '$T']
EXTRA = ['Json?', 'Expression<Boolean>', 'Collection<Collection<Int?>?>?', 'int?', '_x9?', 'Collection?', 'Collection<Int>>?',
         '?Int', 'Int?>', 'Int?<', '$', '$$T', '$1', '$T<X>', '$T??', '$Collection', '$collectionX', '$COLLECTION', '$Collection?',
         'Collection<$Collection>', 'Gauge<$collectionX?>?', '$_', '$T?', '$Tx9', 'Collection<$T?>?', 'Gauge<Expression<$T>>',
         'Gauge<Expression<$T?>?>?', 'Int ?', 'Int? ', 'Int?\n', 'Collection<Int?', 'Collection<Int>?>', 'Collections?',
         'collection<Int>?', 'COLLECTION<Int>', 'Collection<>?', 'Gauge<>', 'Gauge<?>', 'Gauge<Int?>>', 'Opaque<Collection<Opaque<Int?>?>>',
         'A?B?', 'Int?Int', 'Int??Int', 'Gauge<Int??>', 'Gauge<Int>??', 'Collection<Gauge<Int?>?>?', 'Any?', 'Float?', 'Gauge<Any>',
         'Int\u00e9?', 'Int?\u00e9', '$\u00e9']

MAP_MARKER = '# Map<String,V> term rows'
MAP_SECTION = [
    MAP_MARKER + ". Written by tools/grammar/port-type-names.py like the rows above, each kind prefixed 'map:'. A key is the atom String in any case and nothing else (MapKey); "
    "a comma after any other head, a third argument and a bare Map are refused as the other syntax faults.",
]
MAP_KEYS = ['String', 'string', 'STRING', 'Int', 'String?', 'Collection<String>', '$T', 'Gauge<String>', 'Json', 'Map<String,String>',
            'collection', 'Foo', 'Str', '']
MAP_VALUES = ['Int', 'Int?', 'Collection<Int>', 'Map<String,Int>', 'Gauge<Int>', '$T', '$T?', 'Json', 'Json?',
              'Collection<Map<String,Int>>', '']
MAP_EXTRA = ['Map', 'Map?', 'Map<', 'Map<>', 'Map<,>', 'Map<String', 'Map<String,', 'Map<String,Int', 'Map<String>', 'Map<String>>',
             'Map<String,Int,Int>', 'Map<String,Int,>', 'Map<String,,Int>', 'Map<String, Int>', 'Map< String,Int>', 'Map<String,Int >',
             'Map<Int>', 'Map<String?>', 'Map<String?,Int>', 'Map<String<Int>,Int>', 'Map<$T,Int>', 'Map<$T,$T>', 'Map<?,Int>',
             'Map<String,?>', 'Map<String,Int>>', 'Map<String,Int>?>', 'Map<String,Int>??', 'Map<String,Int??>', 'Map<String,Int?>?',
             'MAP<String,Int>', 'map<String,Int>', 'mapx<String,Int>', 'Maps<String,Int>', 'Mapx', 'map', 'MAP', 'Gauge<Int,Int>',
             'Gauge<Int,Map<String,Int>>', 'Gauge<Map<String,Int>,Int>', 'Gauge<Map<String,Int>>', 'Collection<Int,Int>', 'Collection<Int,>',
             'Collection<Map<String,Int>,Int>', 'Int,Int', 'Int,', 'Map<String,Int>,Int',
             'Map<String,Map<String,Map<String,Map<String,Int>>>>', 'Collection<Collection<Map<String,Collection<Int>>>>',
             'Map<String,Collection<Map<String,Int?>?>?>?', 'Expression<Map<String,Int>>', 'Map<String,Expression<Int>>',
             'Map<String,Any>', 'Map<String,Float>', 'Map<string,int>', 'Map<String\u00e9,Int>', 'Map<\u00e9,Int>', 'Map<String,\u00e9>',
             'Map<String,List<Int>>', 'Collection<Map<String,List<Int>>>', 'Collection<Collection<Map<String,List<Int>>>>']

RESERVED_SECTION = [
    RESERVED_MARKER + ", which the vocabulary does not hold. 'reserved' rows: a well-formed document term and the reserved name it holds, outermost first ('-' for none).",
    "# A stored term, a registration or a plugin declaration holding a reserved name is refused as port-type-alias, in any case and at any depth. A 'term' row's canonical name above is the vocabulary's: neither Float nor Any is an alias of anything, so each stays as written.",
]
RESERVED_ATOMS = ['Any', 'any', 'ANY', 'aNy', 'Float', 'float', 'FLOAT', 'fLoAt', 'Anything', 'Floats', 'Int', 'Number']
RESERVED_WRAPS = ['%s', '%s?', 'Collection<%s>', 'Collection<%s>?', 'Collection<%s?>', 'Collection<Collection<%s>>', 'Gauge<%s>',
                 'Gauge<%s>?', 'Gauge<Collection<%s>>', 'Collection<Gauge<%s>>', '%s<Int>']
RESERVED_EXTRA = ['Any<Float>', 'Float<Any>', 'Gauge<Any<Int>>', 'Collection<Float>?', 'Gauge<Float>', 'Collection<Collection<Collection<float>>>']

SECTION = [
    MARKER + '. Both grammars read one lexer; shapes write a nullable level with a leading \'?\', a constructor as Name(argument) and a parameter as $Name.',
    "# name; 'doc' shape (well-formed in both grammars) | 'decl' shape DocFault DocPosition (well-formed only under the declaration grammar) | 'refused' Fault position (refused by both, alike) | 'declrefused' DeclFault DeclPosition DocFault DocPosition.",
    "# Rows after this line are written by tools/grammar/port-type-names.py from the grammar in docs/reference/port-types.md (Names, Grammar), never from either half. A fault position is the index of the character that stops the sentence; after a '$' the identifier's index. Every 'term' and 'syntax' row above reads the same under the declaration grammar unless its name holds a '$'.",
]


def section_rows(seen, given=None):
    names = []
    for n in range(1, 5) if given is None else []:
        names += [''.join(c) for c in itertools.product(TOKENS, repeat=n)]
    rows, done = [], set()
    for name in (names + EXTRA if given is None else given):
        if name in seen or name in done:
            continue
        done.add(name)
        d, c = parse(name), parse(name, True)
        if d[0] == 'ok':
            assert c == d
            rows.append([escape(name), 'doc', d[1]])
        elif c[0] == 'ok':
            rows.append([escape(name), 'decl', c[1], d[1], str(d[2])])
        elif c == d:
            rows.append([escape(name), 'refused', d[1], str(d[2])])
        else:
            rows.append([escape(name), 'declrefused', c[1], str(c[2]), d[1], str(d[2])])
    return ['\t'.join(r) for r in rows]


def map_rows(seen):
    names = ['Map<%s,%s>' % (k, v) for k in MAP_KEYS for v in MAP_VALUES] + ['Map<String,%s>?' % v for v in MAP_VALUES]
    rows = []
    for row in section_rows(seen, names + MAP_EXTRA):
        fields = row.split('\t')
        fields[1] = 'map:' + fields[1]
        rows.append('\t'.join(fields))
    return rows


def reserved_rows():
    names, done = [], set()
    for atom in RESERVED_ATOMS:
        for wrap in RESERVED_WRAPS:
            names.append(wrap % atom)
    for name in names + RESERVED_EXTRA:
        if name in done or parse(name)[0] != 'ok':
            continue
        done.add(name)
    return ['\t'.join([escape(n), 'reserved', reserved_name(n)]) for n in sorted(done)]


def rewrite_canonical(line):
    if line.startswith('# fields:'):
        return FIELDS
    f = line.split('\t')
    if len(f) > 4 and f[1] == 'term':
        f[3] = escape(element_of(unescape(f[0]), int(f[2])))
        f[4] = canonical_of(int(f[2]), f[3])
    return '\t'.join(f)


def outcome(parsed):
    return 'ok' if parsed[0] == 'ok' else FAULT_AT % (parsed[1], parsed[2])


def row_reserved(name, f, d, c):
    return d[0] == 'ok' and c == d and reserved_name(name) == f[2]


def row_term(name, f, d, c):
    return (d[0] == 'ok' and c[0] == 'ok' and f[3] == escape(element_of(name, int(f[2])))
            and f[4] == canonical_of(int(f[2]), f[3]))


def row_syntax(name, f, d, c):
    return outcome(d) == FAULT_AT % (f[2], f[3]) and ('$' in name or c == d)


def row_doc(name, f, d, c):
    return d == ('ok', f[2], None) and c == d


def row_decl(name, f, d, c):
    return c == ('ok', f[2], None) and outcome(d) == FAULT_AT % (f[3], f[4])


def row_refused(name, f, d, c):
    return outcome(d) == FAULT_AT % (f[2], f[3]) and c == d


def row_declrefused(name, f, d, c):
    return outcome(c) == FAULT_AT % (f[2], f[3]) and outcome(d) == FAULT_AT % (f[4], f[5])


ROW_CHECKS = {
    'reserved': row_reserved,
    'term': row_term,
    'syntax': row_syntax,
    'doc': row_doc,
    'decl': row_decl,
    'refused': row_refused,
    'declrefused': row_declrefused,
}


def row_agrees(name, kind, f):
    if kind.startswith('map:'):
        kind = kind[4:]
    d, c = parse(name), parse(name, True)
    check_row = ROW_CHECKS.get(kind)
    return d, c, check_row is not None and check_row(name, f, d, c)


def check(lines):
    bad = 0
    for number, line in enumerate(lines, 1):
        if not line or line[0] == '#':
            continue
        f = line.split('\t')
        d, c, ok = row_agrees(unescape(f[0]), f[1], f)
        if not ok:
            bad += 1
            print('line %d differs: %r  doc=%s decl=%s' % (number, line[:100], d, c))
    return bad


def main():
    mode = sys.argv[1] if len(sys.argv) > 1 else '--check'
    lines = open(PATH, encoding='utf8').read().split('\n')
    if lines and lines[-1] == '':
        lines.pop()
    if mode == '--check':
        bad = check(lines)
        print('%d rows checked, %d differ' % (len([l for l in lines if l and l[0] != '#']), bad))
        sys.exit(1 if bad else 0)
    if mode == '--write':
        cut = next(i for i, l in enumerate(lines) if l.startswith(MARKER))
        head = [rewrite_canonical(l) for l in lines[:cut]]
        seen = {unescape(l.split('\t')[0]) for l in head if l and l[0] != '#'}
        open(PATH, 'w', encoding='utf8').write(
            '\n'.join(head + SECTION + section_rows(seen) + MAP_SECTION + map_rows(seen) + RESERVED_SECTION + reserved_rows()) + '\n')
        return
    if mode == '--write-map':
        start = next((i for i, l in enumerate(lines) if l.startswith(MAP_MARKER)), None)
        end = next(i for i, l in enumerate(lines) if l.startswith(RESERVED_MARKER))
        seen = {unescape(l.split('\t')[0]) for l in lines[:start if start is not None else end]
                if l and l[0] != '#'}
        lines[(start if start is not None else end):end] = MAP_SECTION + map_rows(seen)
        open(PATH, 'w', encoding='utf8').write('\n'.join(lines) + '\n')
        return
    sys.exit('usage: port-type-names.py --check | --write | --write-map')


if __name__ == '__main__':
    main()
