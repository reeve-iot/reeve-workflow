/** A member name found twice in one object, and the path of that object; `name` is null for a member name that does
 * not decode (an unpaired surrogate), which no text can spell. */
export interface RepeatedMember {
  name: string | null
  path: string
}

interface Frame {
  array: boolean
  path: string
  names: Set<string>
  index: number
  key: string
  awaitingKey: boolean
}

const PLAIN_NAME = /^[A-Za-z0-9_-]+$/
const UNPAIRED_SURROGATE = /[\uD800-\uDBFF](?![\uDC00-\uDFFF])|(?<![\uD800-\uDBFF])[\uDC00-\uDFFF]/

const quotedName = (name: string): string => name.replaceAll('\\', String.raw`\\`).replaceAll("'", String.raw`\'`)

const childPath = (path: string, name: string): string =>
  PLAIN_NAME.test(name) ? `${path}.${name}` : `${path}['${quotedName(name)}']`

/** The same sentence the backend gives for a repeated member name. */
export const describeRepeatedMember = (repeat: RepeatedMember): string =>
  repeat.name === null
    ? 'the text holds an unpaired surrogate'
    : `the member name '${repeat.name}' occurs more than once in the object at ${repeat.path}`

interface Scan {
  readonly text: string
  readonly stack: Frame[]
  at: number
}

const valuePath = (stack: readonly Frame[]): string => {
  const top = stack.at(-1)
  if (top === undefined) return '$'
  return top.array ? `${top.path}[${top.index}]` : childPath(top.path, top.key)
}

const afterValue = (stack: readonly Frame[]): void => {
  const top = stack.at(-1)
  if (top?.array) top.index++
}

const openContainer = (scan: Scan, char: string): void => {
  scan.stack.push({ array: char === '[', path: valuePath(scan.stack), names: new Set(), index: 0, key: '', awaitingKey: char === '{' })
  scan.at++
}

const closeContainer = (scan: Scan): void => {
  scan.stack.pop()
  afterValue(scan.stack)
  scan.at++
}

const awaitNextKey = (scan: Scan): void => {
  const top = scan.stack.at(-1)
  if (top !== undefined && !top.array) top.awaitingKey = true
  scan.at++
}

const closingQuote = (text: string, at: number): number | undefined => {
  let end = at + 1
  while (end < text.length && text[end] !== '"') end += text[end] === '\\' ? 2 : 1
  return end >= text.length ? undefined : end
}

const recordMemberName = (top: Frame, token: string): RepeatedMember | undefined => {
  const name = JSON.parse(token) as string
  if (UNPAIRED_SURROGATE.test(name)) return { name: null, path: top.path }
  if (top.names.has(name)) return { name, path: top.path }
  top.names.add(name)
  top.key = name
  top.awaitingKey = false
  return undefined
}

const scanString = (scan: Scan): RepeatedMember | undefined | 'unterminated' => {
  const end = closingQuote(scan.text, scan.at)
  if (end === undefined) return 'unterminated'
  const top = scan.stack.at(-1)
  if (top?.awaitingKey) {
    const repeated = recordMemberName(top, scan.text.slice(scan.at, end + 1))
    if (repeated !== undefined) return repeated
  } else {
    afterValue(scan.stack)
  }
  scan.at = end + 1
  return undefined
}

const scanScalar = (scan: Scan): void => {
  while (scan.at < scan.text.length && !' \t\r\n,]}'.includes(scan.text[scan.at]!)) scan.at++
  afterValue(scan.stack)
}

const scanToken = (scan: Scan): RepeatedMember | undefined | 'unterminated' => {
  const char = scan.text[scan.at]!
  if (char === '"') return scanString(scan)
  if (char === '{' || char === '[') openContainer(scan, char)
  else if (char === '}' || char === ']') closeContainer(scan)
  else if (char === ',') awaitNextKey(scan)
  else if (' \t\r\n:'.includes(char)) scan.at++
  else scanScalar(scan)
  return undefined
}

/** The first member name, in document order at any depth of the JSON `text`, that its object already holds, or one that
 * does not decode. `JSON.parse` keeps the last of two silently, so the text is scanned; text that ends early ends the scan. */
export function findRepeatedMember(text: string): RepeatedMember | undefined {
  const scan: Scan = { text, stack: [], at: 0 }
  while (scan.at < text.length) {
    const outcome = scanToken(scan)
    if (outcome === 'unterminated') return undefined
    if (outcome !== undefined) return outcome
  }
  return undefined
}
