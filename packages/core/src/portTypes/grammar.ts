import { foldAsciiCase } from './ascii.js'

/** Why a port type name is not a sentence of the grammar in docs/reference/port-types.md. The same members as the backend's
 * `PortTypeSyntaxFault`, so a finding can be acted on by its fault rather than by its wording. */
export type PortTypeSyntaxFault =
  | 'Absent'
  | 'Empty'
  | 'IllegalCharacter'
  | 'ExpectedTypeName'
  | 'CollectionWithoutBracket'
  | 'ReservedCollectionPrefix'
  | 'MissingClose'
  | 'UnexpectedOpen'
  | 'UnexpectedClose'
  | 'DoubleNullable'
  | 'MapWithoutBracket'
  | 'MapKey'
  | 'MapWithoutValue'

/** Which grammar a term is read under. `document` is a stored document, an API value or a `typeArguments` value, and
 * a `$` there is an illegal character; `declaration` is a block or plugin declaration, which may also write `$T`. */
export type PortTermGrammar = 'document' | 'declaration'

/** A port type read into a tree: a `constructor` continues through its `argument`, and a map also holds its `key`. `nullable` is
 * the level's own `?`; the `null` kind is the literal's term. Only `parsePortTerm` validates names. */
export type PortTerm =
  | { readonly kind: 'null'; readonly nullable: true }
  | { readonly kind: 'atom' | 'parameter'; readonly name: string; readonly nullable: boolean }
  | {
      readonly kind: 'constructor'
      readonly name: string
      readonly key?: { readonly kind: 'atom'; readonly name: string; readonly nullable: false }
      readonly argument: PortTerm
      readonly nullable: boolean
    }

export interface ParsedPortTerm {
  ok: true
  term: PortTerm
}

/** A well-formed name as the editor's registry reads it: `depth` non-nullable `Collection` wraps around `element`, the
 * rest of the name as it was written, an atom unless that rest is nullable or a constructor. */
export interface PortTypeNameTerm {
  ok: true
  depth: number
  element: string
}

/** A refusal: the fault, the UTF-16 index it was found at, and, for some faults, a hint for the author. */
export interface PortTypeSyntaxError {
  ok: false
  fault: PortTypeSyntaxFault
  position: number
  hint?: string
}

export type ParsedPortTypeName = PortTypeNameTerm | PortTypeSyntaxError

const KEYWORD = 'Collection'
const BRACKET_PREFIX = `${KEYWORD}<`
const MAP_KEYWORD = 'Map'

type MapKey = { readonly kind: 'atom'; readonly name: string; readonly nullable: false }

const isIdentStart = (c: string): boolean => (c >= 'A' && c <= 'Z') || (c >= 'a' && c <= 'z') || c === '_'
const isIdentPart = (c: string): boolean => isIdentStart(c) || (c >= '0' && c <= '9')

const isWhiteSpace = (code: number): boolean =>
  (code >= 0x09 && code <= 0x0d) || code === 0x85 || /[\p{Zs}\p{Zl}\p{Zp}]/u.test(String.fromCodePoint(code))
const isControl = (code: number): boolean => code <= 0x1f || (code >= 0x7f && code <= 0x9f)
const isSurrogate = (code: number): boolean => code >= 0xd800 && code <= 0xdfff

const refuse = (fault: PortTypeSyntaxFault, position: number, hint?: string): PortTypeSyntaxError =>
  hint === undefined ? { ok: false, fault, position } : { ok: false, fault, position, hint }

function illegalCharacter(text: string, position: number): PortTypeSyntaxError {
  const code = text.charCodeAt(position)
  const hint = isWhiteSpace(code)
    ? 'white space'
    : isControl(code)
      ? 'a control character'
      : isSurrogate(code) || code > 0x7e
        ? 'a non-ASCII character'
        : `'${text.charAt(position)}'`
  return refuse('IllegalCharacter', position, hint)
}

/** The term of the literal `null`: assignable to every nullable term and to nothing else. */
export const NULL_PORT_TERM: PortTerm = { kind: 'null', nullable: true }

type Head = { name: string; key?: MapKey }

type ReadStep =
  | { readonly step: 'head'; readonly head: Head; readonly next: number }
  | { readonly step: 'leaf'; readonly name: string; readonly parameter: boolean; readonly next: number }

type ReadHeads = { heads: Head[]; leaf: string; parameter: boolean; next: number }

type ReadClosings = { nullable: boolean[]; next: number }

const isTermStop = (c: string): boolean => c === '<' || c === '>' || c === '?'

function readIdentEnd(text: string, start: number, follows: string): number | PortTypeSyntaxError {
  if (!isIdentStart(text.charAt(start))) return illegalCharacter(text, start)
  let end = start + 1
  while (end < text.length && isIdentPart(text.charAt(end))) end++
  if (end < text.length && !follows.includes(text.charAt(end))) return illegalCharacter(text, end)
  return end
}

function readParameter(text: string, at: number, declaration: boolean): ReadStep | PortTypeSyntaxError {
  if (!declaration) return illegalCharacter(text, at)
  const start = at + 1
  if (start >= text.length || isTermStop(text.charAt(start))) return refuse('ExpectedTypeName', start)
  const end = readIdentEnd(text, start, '<>?')
  if (typeof end !== 'number') return end
  if (text.charAt(end) === '<') return refuse('UnexpectedOpen', end)
  return { step: 'leaf', name: text.slice(start, end), parameter: true, next: end }
}

function refuseReservedName(ident: string, at: number, opens: boolean): PortTypeSyntaxError | undefined {
  if (ident === KEYWORD) {
    return opens ? undefined : refuse('CollectionWithoutBracket', at, 'write Collection<T> with the type of its elements')
  }
  if (foldAsciiCase(ident).startsWith('collection')) {
    return refuse('ReservedCollectionPrefix', at, 'write Collection<T> with the type of its elements')
  }
  if (ident === MAP_KEYWORD && !opens) return refuse('MapWithoutBracket', at, 'write Map<String,V> with the type of its values')
  return undefined
}

function readStep(text: string, at: number, declaration: boolean): ReadStep | PortTypeSyntaxError {
  if (at >= text.length) return refuse('ExpectedTypeName', at)
  const first = text.charAt(at)
  if (isTermStop(first)) return refuse('ExpectedTypeName', at)
  if (first === '$') return readParameter(text, at, declaration)
  const end = readIdentEnd(text, at, '<>?')
  if (typeof end !== 'number') return end
  const ident = text.slice(at, end)
  const opens = text.charAt(end) === '<'
  const refused = refuseReservedName(ident, at, opens)
  if (refused !== undefined) return refused
  if (ident === MAP_KEYWORD) {
    const key = readMapKey(text, end + 1, declaration)
    if ('fault' in key) return key.fault
    return { step: 'head', head: { name: MAP_KEYWORD, key: key.term }, next: key.next }
  }
  return opens ? { step: 'head', head: { name: ident }, next: end + 1 } : { step: 'leaf', name: ident, parameter: false, next: end }
}

function readHeads(text: string, declaration: boolean): ReadHeads | PortTypeSyntaxError {
  const heads: Head[] = []
  let at = 0
  for (;;) {
    const read = readStep(text, at, declaration)
    if ('fault' in read) return read
    if (read.step === 'leaf') return { heads, leaf: read.name, parameter: read.parameter, next: read.next }
    heads.push(read.head)
    at = read.next
  }
}

function unexpectedAt(text: string, at: number): PortTypeSyntaxError {
  const c = text.charAt(at)
  return c === '>' ? refuse('UnexpectedClose', at) : c === '<' ? refuse('UnexpectedOpen', at) : illegalCharacter(text, at)
}

function readNullable(text: string, at: number): { question: boolean; next: number } | PortTypeSyntaxError {
  if (text.charAt(at) !== '?') return { question: false, next: at }
  const next = at + 1
  if (text.charAt(next) === '?') return refuse('DoubleNullable', next)
  return { question: true, next }
}

function readClose(text: string, at: number): number | PortTypeSyntaxError {
  if (at >= text.length) return refuse('MissingClose', at)
  return text.charAt(at) === '>' ? at + 1 : unexpectedAt(text, at)
}

function readClosings(text: string, start: number, levels: number): ReadClosings | PortTypeSyntaxError {
  const nullable: boolean[] = []
  let at = start
  for (let level = 0; level <= levels; level++) {
    const opened = level === 0 ? at : readClose(text, at)
    if (typeof opened !== 'number') return opened
    const read = readNullable(text, opened)
    if ('fault' in read) return read
    nullable.push(read.question)
    at = read.next
  }
  return { nullable, next: at }
}

function buildTerm(read: ReadHeads, nullable: readonly boolean[]): PortTerm {
  let term: PortTerm = { kind: read.parameter ? 'parameter' : 'atom', name: read.leaf, nullable: nullable[0] === true }
  for (let k = 0; k < read.heads.length; k++) {
    const head = read.heads[read.heads.length - 1 - k]
    term = {
      kind: 'constructor', name: head?.name ?? '', ...(head?.key === undefined ? {} : { key: head.key }), argument: term, nullable: nullable[k + 1] === true,
    }
  }
  return term
}

/** Reads a port type as written, with no trimming and no repair, under `grammar` (`document` by default). Iterative,
 * so a name of any depth parses without growing the stack. `null` and `undefined` are `Absent`, `''` is `Empty`. */
export function parsePortTerm(
  text: string | null | undefined,
  grammar: PortTermGrammar = 'document',
): ParsedPortTerm | PortTypeSyntaxError {
  if (text === null || text === undefined) return refuse('Absent', 0)
  if (text.length === 0) return refuse('Empty', 0)

  const read = readHeads(text, grammar === 'declaration')
  if ('fault' in read) return read
  const closings = readClosings(text, read.next, read.heads.length)
  if ('fault' in closings) return closings
  if (closings.next !== text.length) return unexpectedAt(text, closings.next)
  return { ok: true, term: buildTerm(read, closings.nullable) }
}

function readMapKey(text: string, at: number, declaration: boolean): { term: MapKey; next: number } | { fault: PortTypeSyntaxError } {
  const c = text.charAt(at)
  if (at >= text.length || c === '<' || c === '>' || c === '?') return { fault: refuse('ExpectedTypeName', at) }
  if (c === '$') return { fault: declaration ? refuse('MapKey', at) : illegalCharacter(text, at) }
  if (!isIdentStart(c)) return { fault: illegalCharacter(text, at) }
  let end = at + 1
  while (end < text.length && isIdentPart(text.charAt(end))) end++
  const after = text.charAt(end)
  if (end < text.length && after !== '<' && after !== '>' && after !== '?' && after !== ',') return { fault: illegalCharacter(text, end) }
  if (foldAsciiCase(text.slice(at, end)) !== 'string' || (end < text.length && (after === '<' || after === '?'))) return { fault: refuse('MapKey', at) }
  if (end >= text.length || after === '>') return { fault: refuse('MapWithoutValue', end) }
  return { term: { kind: 'atom', name: text.slice(at, end), nullable: false }, next: end + 1 }
}

/** Writes a term in the one notation: constructor heads around their argument in angle brackets, a `$` before a
 * parameter, a `?` after each nullable level. Reading the result gives an equal term. The null literal's term is
 * `null`, which no grammar reads. */
export function formatPortTerm(term: PortTerm): string {
  if (term.kind === 'null') return 'null'
  const closing: boolean[] = []
  let text = ''
  let node: PortTerm = term
  while (node.kind === 'constructor') {
    const keyText = node.key === undefined ? '' : `${node.key.name},`
    text += `${node.name}<${keyText}`
    closing.push(node.nullable)
    node = node.argument
  }
  if (node.kind === 'null') return 'null'
  text += (node.kind === 'parameter' ? '$' : '') + node.name + (node.nullable ? '?' : '')
  for (let k = closing.length - 1; k >= 0; k--) text += closing[k] === true ? '>?' : '>'
  return text
}

/** The type of a collecting block's declared output `X` whose stored type is `type`: `Collection<T?>`, or `Collection<T>` when
 * `T` is already nullable. A text that is not a term in the document grammar is answered as it is: the grading reports it. */
export function collectedPortType(type: string): string {
  const parsed = parsePortTerm(type, 'document')
  if (!parsed.ok) return type
  return formatPortTerm({ kind: 'constructor', name: KEYWORD, argument: { ...parsed.term, nullable: true } as PortTerm, nullable: false })
}

const hasKey = (term: PortTerm): boolean => term.kind === 'constructor' && term.key !== undefined

function sameLevel(x: PortTerm, y: PortTerm): boolean {
  if (x.kind !== y.kind || x.nullable !== y.nullable) return false
  if (x.kind === 'null' || y.kind === 'null') return true
  if (x.kind === 'parameter' ? x.name !== y.name : foldAsciiCase(x.name) !== foldAsciiCase(y.name)) return false
  return hasKey(x) === hasKey(y)
}

/** Whether two terms are the same type: names compare ASCII case-insensitively, a parameter's exactly. */
export function portTermsEqual(a: PortTerm, b: PortTerm): boolean {
  let x: PortTerm | undefined = a
  let y: PortTerm | undefined = b
  while (x !== undefined && y !== undefined) {
    if (x === y) return true
    if (!sameLevel(x, y)) return false
    x = x.kind === 'constructor' ? x.argument : undefined
    y = y.kind === 'constructor' ? y.argument : undefined
  }
  return x === undefined && y === undefined
}

/** Parses a port type name as written, with no trimming and no repair, under the document grammar, and reads it the
 * way the registry does: the non-nullable `Collection` levels it opens with, and the rest. `null` and `undefined`
 * are `Absent`, `''` is `Empty`. */
export function parsePortTypeName(text: string | null | undefined): ParsedPortTypeName {
  const parsed = parsePortTerm(text)
  if (!parsed.ok) return parsed
  let term = parsed.term
  let depth = 0
  while (term.kind === 'constructor' && term.name === KEYWORD && !term.nullable) {
    depth++
    term = term.argument
  }
  if (term.kind === 'atom' && !term.nullable) {
    return { ok: true, depth, element: term.name }
  }
  return { ok: true, depth, element: formatPortTerm(term) }
}

/** Writes a term in the one notation, `Collection<…>` around the element. It does not check the element: a caller
 * that passes one `parsePortTypeName` would refuse gets text it refuses. */
export function formatPortTypeName(depth: number, element: string): string {
  if (!Number.isInteger(depth) || depth < 0) {
    throw new RangeError(`A port type's depth must be a non-negative integer; got ${String(depth)}.`)
  }
  return BRACKET_PREFIX.repeat(depth) + element + '>'.repeat(depth)
}

const FAULT_TEXT: Record<PortTypeSyntaxFault, string> = {
  Absent: 'the type is missing',
  Empty: 'the type is blank',
  IllegalCharacter: 'an illegal character',
  ExpectedTypeName: 'a type name was expected',
  CollectionWithoutBracket: 'Collection needs a bracketed element',
  ReservedCollectionPrefix: "names starting with 'collection' are reserved",
  MissingClose: "a closing '>' was expected",
  UnexpectedOpen: "an unexpected '<'",
  UnexpectedClose: "an unexpected '>'",
  DoubleNullable: "a second '?' after '?'",
  MapWithoutBracket: 'Map needs a bracketed key and value',
  MapKey: 'the key of a Map must be String',
  MapWithoutValue: "a ',' and the value type were expected after the key",
}

/** The message the backend's `PortTypeSyntaxError.Message` gives for the same refusal, word for word, so a
 * finding reads the same on both sides. An absent name is quoted as `''`, as the backend quotes it. */
export function describePortTypeSyntaxError(text: string | null | undefined, error: PortTypeSyntaxError): string {
  const head = `'${text ?? ''}' is not a port type name: ${FAULT_TEXT[error.fault]} at ${String(error.position)}.`
  return error.hint === undefined ? head : `${head} ${error.hint}.`
}
