import { describe, expect, it } from 'vitest'
import type { BlockTypeDescriptor } from '../model/blockType.js'
import type { WorkflowNode } from '../model/workflow.js'
import { documentNodeLabels, visibleNodeName } from './nodeLabels.js'

const at = (id: string, blockTypeId: string, extra: Partial<WorkflowNode> = {}): WorkflowNode =>
  ({ id, blockTypeId, position: { x: 0, y: 0 }, configuration: {}, ...extra })
const compare: BlockTypeDescriptor = { blockTypeId: 'compare', displayName: 'Compare', inputs: [], outputs: [] }

describe('documentNodeLabels', () => {
  it('adds the id where another node anywhere in the document has the same name, never to an entry or exit node', () => {
    const inner = at('inner', 'compare')
    const innerEntry = at('__workflow_input__', 'WorkflowInput')
    const outer = at('outer', 'compare')
    const lone = at('lone', 'notify')
    const entry = at('__workflow_input__', 'WorkflowInput')
    const box = at('box', 'box', { subCanvases: { Body: { nodes: [innerEntry, inner], edges: [] } } })
    const label = documentNodeLabels({ nodes: [entry, outer, box, lone] }, [compare])

    expect([outer, inner, lone, entry, innerEntry].map(label)).toEqual(['Compare (outer)', 'Compare (inner)', 'notify', 'WorkflowInput', 'WorkflowInput'])
  })

  it('adds the canvas where nodes called alike share an id on different canvases, leaving the root one plain', () => {
    const body = () => ({ Body: { nodes: [at('c', 'compare')], edges: [] } })
    const root = at('c', 'compare')
    const first = at('box1', 'box', { subCanvases: body() })
    const second = at('box2', 'box', { subCanvases: { Then: { nodes: [at('x', 'box', { subCanvases: body() })], edges: [] } } })
    const label = documentNodeLabels({ nodes: [root, first, second] }, [compare])
    const inner = (box: WorkflowNode, branch: string) => box.subCanvases?.[branch]?.nodes[0] as WorkflowNode

    expect([root, inner(first, 'Body'), inner(inner(second, 'Then'), 'Body')].map(label))
      .toEqual(['Compare (c)', 'Compare (c in box1→Body)', 'Compare (c in box2→Then/x→Body)'])
  })
})

describe('a node with its own name', () => {
  it('is shown by it, else by its block type, else by the block type id, and an entry node ignores it', () => {
    expect([
      visibleNodeName(at('a', 'compare', { displayName: 'Gate' }), [compare]),
      visibleNodeName(at('b', 'compare'), [compare]),
      visibleNodeName(at('c', 'notify'), [compare]),
      visibleNodeName(at('d', 'notify', { displayName: 'Ping' }), [compare]),
      visibleNodeName(at('__workflow_input__', 'WorkflowInput', { displayName: 'Kick off' }), [compare]),
    ]).toEqual(['Gate', 'Compare', 'notify', 'Ping', 'WorkflowInput'])
  })

  it('is told apart from another of the same visible name at any depth, and no longer collides with its type', () => {
    const inner = at('inner', 'compare', { displayName: 'Gate' })
    const outer = at('outer', 'compare', { displayName: 'Gate' })
    const lone = at('lone', 'compare', { displayName: 'Is it late' })
    const plain = at('plain', 'compare')
    const box = at('box', 'box', { subCanvases: { Body: { nodes: [inner], edges: [] } } })
    const label = documentNodeLabels({ nodes: [outer, lone, plain, box] }, [compare])

    expect([outer, inner, lone, plain].map(label)).toEqual(['Gate (outer)', 'Gate (inner)', 'Is it late', 'Compare'])
  })
})
