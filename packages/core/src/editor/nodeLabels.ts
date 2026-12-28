import type { BlockTypeDescriptor } from '../model/blockType.js'
import type { WorkflowDefinition, WorkflowNode } from '../model/workflow.js'
import { WORKFLOW_INPUT_BLOCK_TYPE_ID, WORKFLOW_OUTPUT_BLOCK_TYPE_ID } from '../model/workflow.js'

const isBoundary = (node: Pick<WorkflowNode, 'blockTypeId'>): boolean =>
  node.blockTypeId === WORKFLOW_INPUT_BLOCK_TYPE_ID || node.blockTypeId === WORKFLOW_OUTPUT_BLOCK_TYPE_ID

/** The name `node` is shown by: its `displayName`, else its block type's display name in `blockTypes`, else its block
 * type id. An entry or exit node's `displayName` is ignored. */
export function visibleNodeName(
  node: Pick<WorkflowNode, 'blockTypeId' | 'displayName'>, blockTypes: readonly BlockTypeDescriptor[],
): string {
  const own = isBoundary(node) ? undefined : node.displayName
  return own ?? blockTypes.find((b) => b.blockTypeId === node.blockTypeId)?.displayName ?? node.blockTypeId
}

interface PlacedNode {
  node: WorkflowNode
  name: string
  path: string
}

interface NameCounts {
  byName: Map<string, number>
  byNameAndId: Map<string, number>
}

function placeNodes(definition: Pick<WorkflowDefinition, 'nodes'>, nameOf: (node: WorkflowNode) => string): PlacedNode[] {
  const placed: PlacedNode[] = []
  const work: { nodes: WorkflowNode[], path: string }[] = [{ nodes: definition.nodes, path: '' }]
  for (let canvas = work.pop(); canvas !== undefined; canvas = work.pop()) {
    for (const node of canvas.nodes) {
      placed.push({ node, name: nameOf(node), path: canvas.path })
      for (const [branch, sub] of Object.entries(node.subCanvases ?? {})) {
        const parentPath = canvas.path === '' ? '' : `${canvas.path}/`
        work.push({ nodes: sub.nodes, path: `${parentPath}${node.id}→${branch}` })
      }
    }
  }
  return placed
}

function countNames(placed: readonly PlacedNode[]): NameCounts {
  const count = (counts: Map<string, number>, key: string) => counts.set(key, (counts.get(key) ?? 0) + 1)
  const byName = new Map<string, number>()
  const byNameAndId = new Map<string, number>()
  for (const { node, name } of placed) {
    if (isBoundary(node)) continue
    count(byName, name)
    count(byNameAndId, JSON.stringify([name, node.id]))
  }
  return { byName, byNameAndId }
}

function labelOfPlaced({ node, name, path }: PlacedNode, counts: NameCounts): string {
  if (isBoundary(node) || (counts.byName.get(name) ?? 0) < 2) return name
  if ((counts.byNameAndId.get(JSON.stringify([name, node.id])) ?? 0) < 2 || path === '') return `${name} (${node.id})`
  return `${name} (${node.id} in ${path})`
}

/** How a finding names a node of `definition`: its `visibleNodeName`. When another node anywhere in the document has
 * the same name, the node id follows in parentheses, `Compare (n2)`; when a node of that name on another canvas also
 * has that id, a node off the root canvas adds its canvas, `Compare (n2 in box→Body)`. An entry or exit node is never
 * suffixed. The compiler's diagnostics use the same text, in quotes. Pass the result as `validateNodes`' `nodeLabel`
 * when calling it directly. A node is placed by identity: ask for the node objects of `definition` itself; any other
 * node is named without its canvas. */
export function documentNodeLabels(
  definition: Pick<WorkflowDefinition, 'nodes'>, blockTypes: readonly BlockTypeDescriptor[],
): (node: WorkflowNode) => string {
  const nameOf = (node: WorkflowNode) => visibleNodeName(node, blockTypes)
  const placed = placeNodes(definition, nameOf)
  const counts = countNames(placed)
  const labels = new Map<WorkflowNode, string>()
  for (const entry of placed) {
    if (!labels.has(entry.node)) labels.set(entry.node, labelOfPlaced(entry, counts))
  }
  return (node) => labels.get(node) ?? ((counts.byName.get(nameOf(node)) ?? 0) > 1 && !isBoundary(node) ? `${nameOf(node)} (${node.id})` : nameOf(node))
}
