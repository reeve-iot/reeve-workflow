import type {
  BlockTypeDescriptor,
  CanvasFrame,
  PortInfo,
  PortTypeName,
  WorkflowEdge,
  WorkflowNode,
  WorkflowParameter,
} from '@reeve-iot/workflow-core'
import {
  ERROR_OUTPUT_NAME,
  ERROR_OUTPUT_TYPE,
  WORKFLOW_START_ANCHOR_PORT_NAME,
  addsErrorOutput,
  declaredOutputTerm,
  parseDynamicPorts,
  readMapping,
} from '@reeve-iot/workflow-core'
import type { NodePorts } from './nodePorts.js'

export interface DrawnPort {
  name: string
  displayName: string
  isRequired: boolean
  type?: PortTypeName
}

export interface DrawnPorts {
  inputs: DrawnPort[]
  outputs: DrawnPort[]
}

export interface DrawnPortsSource {
  node: WorkflowNode
  isEntry: boolean
  isSynthetic: boolean
  blockType: BlockTypeDescriptor | undefined
  blockTypes: BlockTypeDescriptor[]
  canvasStack: CanvasFrame[]
  edges: WorkflowEdge[]
  workflowInputParams: WorkflowParameter[]
  workflowOutputParams: WorkflowParameter[]
  hostPorts: NodePorts
}

const noPorts = (): DrawnPorts => ({ inputs: [], outputs: [] })

const pickPort = (p: PortInfo): PortInfo => ({ name: p.name, displayName: p.displayName, isRequired: p.isRequired, type: p.type })

const asDrawnPort = (p: DrawnPort): DrawnPort => ({ name: p.name, displayName: p.displayName, isRequired: p.isRequired, type: p.type })

export function drawnPortsOf(source: DrawnPortsSource): DrawnPorts {
  if (source.isSynthetic) return syntheticPorts(source)
  if (source.blockType) return blockTypePorts(source.node, source.blockType, source.hostPorts)
  return wiredPorts(source.node, source.edges)
}

function syntheticPorts(source: DrawnPortsSource): DrawnPorts {
  const frame = source.canvasStack.at(-1)
  const ports = frame
    ? frameAnchorPorts(frame, source.isEntry, source.blockTypes)
    : workflowAnchorPorts(source.isEntry, source.workflowInputParams, source.workflowOutputParams)
  if (source.isEntry && ports.outputs.length === 0) {
    return { ...ports, outputs: [{ name: WORKFLOW_START_ANCHOR_PORT_NAME, displayName: 'Start', isRequired: false, type: 'Flow' }] }
  }
  return ports
}

function workflowAnchorPorts(isEntry: boolean, inputParams: WorkflowParameter[], outputParams: WorkflowParameter[]): DrawnPorts {
  const params = isEntry ? inputParams : outputParams
  const ports = params.map((p) => ({ name: p.name, displayName: p.displayName, isRequired: isEntry ? false : p.isRequired, type: p.type }))
  return isEntry ? { inputs: [], outputs: ports } : { inputs: ports, outputs: [] }
}

function frameAnchorPorts(frame: CanvasFrame, isEntry: boolean, blockTypes: BlockTypeDescriptor[]): DrawnPorts {
  const parentNode = frame.nodes.find((n) => n.id === frame.parentNodeId)
  const parentBlockType = blockTypes.find((bt) => bt.blockTypeId === parentNode?.blockTypeId)
  if (!parentBlockType) return noPorts()
  return isEntry
    ? { inputs: [], outputs: branchEntryOutputs(frame, parentNode, parentBlockType) }
    : { inputs: branchExitInputs(frame, parentNode, parentBlockType), outputs: [] }
}

function ownerInputPorts(parentBlockType: BlockTypeDescriptor, parentNode: WorkflowNode | undefined): PortInfo[] {
  return parentBlockType.hasDynamicPorts && parentNode
    ? parseDynamicPorts(parentNode.configuration['InputPorts'] as string)
    : (parentBlockType.inputs ?? [])
}

function branchEntryOutputs(frame: CanvasFrame, parentNode: WorkflowNode | undefined, parentBlockType: BlockTypeDescriptor): DrawnPort[] {
  const declared = parentBlockType.subCanvasInputs?.[frame.subCanvasName] ?? []
  const ownerInputs = ownerInputPorts(parentBlockType, parentNode)
  const forwarded = (parentNode?.passthrough ?? [])
    .filter((name) => !declared.some((p) => p.name === name))
    .map((name): DrawnPort => ({ name, displayName: name, isRequired: false, type: ownerInputs.find((i) => i.name === name)?.type }))
  return [...declared, ...forwarded].map(asDrawnPort)
}

function branchExitInputs(frame: CanvasFrame, parentNode: WorkflowNode | undefined, parentBlockType: BlockTypeDescriptor): DrawnPort[] {
  const declared = (parentBlockType.subCanvasOutputs?.[frame.subCanvasName] ?? []).map(asDrawnPort)
  const fromParent = new Map<string, PortInfo>()
  for (const port of parentNode?.outputPorts ?? []) {
    const sourceKey = port.sources?.[frame.subCanvasName]
    if (!sourceKey || declared.some((d) => d.name === sourceKey) || fromParent.has(sourceKey)) continue
    fromParent.set(sourceKey, { name: sourceKey, displayName: sourceKey, isRequired: false, type: port.type })
  }
  return [...declared, ...fromParent.values()]
}

function declaredInputPorts(node: WorkflowNode, blockType: BlockTypeDescriptor, hostPorts: NodePorts): DrawnPort[] {
  const declared = blockType.hasDynamicPorts
    ? parseDynamicPorts(node.configuration['InputPorts'] as string)
    : (blockType.inputs ?? []).map(pickPort)
  return declared.filter((i) => !hostPorts.isInputHidden(i.name)).map((i) => ({ ...i, type: hostPorts.inputType(i) }))
}

function baseOutputPorts(node: WorkflowNode, blockType: BlockTypeDescriptor): DrawnPort[] {
  const staticOutputs = (blockType.outputs ?? []).map((o) => ({ name: o.name, displayName: o.displayName, isRequired: false, type: o.type }))
  const declaredOutputs = (blockType.supportsDeclaredOutputs ? (node.outputPorts ?? []) : [])
    .filter((p) => !staticOutputs.some((s) => s.name === p.name))
    .map((p) => ({ name: p.name, displayName: p.displayName || p.name, isRequired: false, type: declaredOutputTerm(blockType, p) }))
  return blockType.hasDynamicPorts
    ? parseDynamicPorts(node.configuration['OutputPorts'] as string)
    : [...staticOutputs, ...declaredOutputs]
}

function blockTypePorts(node: WorkflowNode, blockType: BlockTypeDescriptor, hostPorts: NodePorts): DrawnPorts {
  const declaredInputs = declaredInputPorts(node, blockType, hostPorts)
  const baseOutputs = baseOutputPorts(node, blockType)
  const extraInputs = hostPorts.hostInputs.filter((d) => !declaredInputs.some((i) => i.name === d.name))
  const passthroughNames = node.passthrough ?? []

  const virtualInputs = passthroughNames
    .filter((name) => !declaredInputs.some((i) => i.name === name) && !extraInputs.some((c) => c.name === name))
    .map((name) => ({ name, displayName: name, isRequired: false }))

  const inputs: DrawnPort[] = [...declaredInputs, ...extraInputs, ...virtualInputs]

  const extraOutputs = hostPorts.hostOutputs.filter((d) => !baseOutputs.some((o) => o.name === d.name))
  const showErrorPort = addsErrorOutput(node, [...baseOutputs, ...extraOutputs])
  const virtualOutputs = passthroughNames
    .filter((name) => !baseOutputs.some((o) => o.name === name) && !extraOutputs.some((c) => c.name === name) && !(showErrorPort && name === ERROR_OUTPUT_NAME))
    .map((name) => {
      const matching = inputs.find((i) => i.name === name)
      return { name, displayName: matching?.displayName ?? name, isRequired: false, type: matching?.type }
    })
  const errorPort = showErrorPort ? [{ name: ERROR_OUTPUT_NAME, displayName: 'Error', isRequired: false, type: ERROR_OUTPUT_TYPE }] : []

  return { inputs, outputs: [...baseOutputs, ...extraOutputs, ...virtualOutputs, ...errorPort] }
}

function wiredPorts(node: WorkflowNode, edges: WorkflowEdge[]): DrawnPorts {
  const fed = new Set<string>()
  const offered = new Set<string>()
  for (const edge of edges) {
    if (edge.targetNodeId === node.id) for (const name of Object.keys(edge.mappings)) fed.add(name)
    if (edge.sourceNodeId === node.id) for (const source of mappedSources(edge)) offered.add(source)
  }
  const bare = (name: string): DrawnPort => ({ name, displayName: name, isRequired: false })
  return { inputs: [...fed].map(bare), outputs: [...offered].map(bare) }
}

function mappedSources(edge: WorkflowEdge): string[] {
  return Object.values(edge.mappings).flatMap((mapping) => {
    const read = readMapping(mapping)
    return !read.literal && read.source !== '' ? [read.source] : []
  })
}
