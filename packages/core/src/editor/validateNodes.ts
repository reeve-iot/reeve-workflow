import type { BlockPort, BlockTypeDescriptor } from '../model/blockType.js'
import type { ValidationFinding, WorkflowEdge, WorkflowNode, VariableMapping, WorkflowParameter } from '../model/workflow.js'
import { ERROR_OUTPUT_NAME, offersErrorOutput, readMapping, WORKFLOW_INPUT_BLOCK_TYPE_ID, WORKFLOW_OUTPUT_BLOCK_TYPE_ID } from '../model/workflow.js'
import { INPUT_PORTS_KEY, OUTPUT_PORTS_KEY } from '../model/storedDocument.js'
import { isGradableTerm } from '../portTypes/closedTerm.js'
import type { PortTypeName } from '../portTypes/name.js'
import type { PortTypeRegistry } from '../portTypes/types.js'
import { parseDynamicPorts } from '../ports/dynamicPorts.js'
import { boundBlockTypes, canvasSorts } from './canvasFrames.js'
import { documentNodeLabels } from './nodeLabels.js'
import { feedsInput, isActiveMapping } from './mappingFeeds.js'
import type { TraceCanvas } from './passthroughTrace.js'
import { hasMalformedStoredPortType, tracedPassthrough } from './passthroughTrace.js'
import type { NodeValidationRule } from './validationRules.js'
import { runNodeRules } from './validationRules.js'

/** A port an exit node takes: a workflow output parameter, or a branch output a container declares. */
export type ExitPort = Pick<WorkflowParameter, 'name' | 'displayName' | 'isRequired' | 'type'>

/** The names a wire may map out of this canvas's entry nodes and into its exit nodes, as the compiler's signature has them. */
export interface CanvasPortNames {
  entry: readonly string[]
  exit: readonly string[]
}

const RESILIENCE: readonly (readonly [string, 'whole' | 'number' | 'boolean'])[] = [
  ['timeoutSeconds', 'whole'], ['retryCount', 'whole'], ['retryEnabled', 'boolean'], ['retryBackoffSeconds', 'number'],
]
const LONGEST_ENGINE_WAIT_SECONDS = 86400
const DESIGN_TIME_PREFIX = '__'
const READS_AS = { whole: 'a whole number', number: 'a number', boolean: 'true or false' } as const

const own = (config: WorkflowNode['configuration'], key: string): unknown =>
  Object.hasOwn(config, key) ? config[key] : undefined
const isFilled = (value: unknown): boolean => value !== undefined && value !== null && value !== ''
const isConfigured = (value: unknown): boolean =>
  value !== undefined && value !== null && !(typeof value === 'number' && !Number.isFinite(value))
const isExpressionText = (value: unknown): boolean => typeof value === 'string' && value.startsWith('expr:')

const isWhole = (value: unknown): value is number =>
  typeof value === 'number' && Number.isInteger(value) && value >= -2147483648 && value <= 2147483647
const readsAs = (value: unknown, kind: 'whole' | 'number' | 'boolean'): boolean =>
  kind === 'whole' ? isWhole(value) : kind === 'number' ? typeof value === 'number' : typeof value === 'boolean'

const mergesConfigKey = (node: WorkflowNode, portName: string): boolean =>
  !RESILIENCE.some(([key]) => key === portName) && !portName.startsWith(DESIGN_TIME_PREFIX) && own(node.configuration, portName) !== undefined
function isFedByConfigValue(node: WorkflowNode, portName: string): boolean {
  return mergesConfigKey(node, portName) && isFilled(own(node.configuration, portName))
}

/** Whether a node is a canvas's entry (`WorkflowInput`) or exit (`WorkflowOutput`) node. */
export const isBoundary = (node: WorkflowNode) =>
  node.blockTypeId === WORKFLOW_INPUT_BLOCK_TYPE_ID || node.blockTypeId === WORKFLOW_OUTPUT_BLOCK_TYPE_ID

function enumLiteralFinding(node: WorkflowNode, label: string, name: string, names: readonly string[], value: unknown): ValidationFinding | undefined {
  if (typeof value === 'string' && names.includes(value)) return undefined
  const allowedValues = names.map((n) => `'${n}'`).join(', ')
  return {
    code: 'literal-port-value-invalid.enum', ruleId: 'literal-port-value-invalid', nodeId: node.id, portName: name,
    params: { nodeLabel: label, portName: name, allowedValues },
    message: `Node '${label}' must set '${name}' to one of ${allowedValues}.`,
  }
}

function dynamicPorts(node: WorkflowNode, blockType: BlockTypeDescriptor | undefined, key: string) {
  const text = own(node.configuration, key)
  return blockType?.hasDynamicPorts && typeof text === 'string' ? parseDynamicPorts(text) : []
}

function configSiteTerms(node: WorkflowNode, blockType: BlockTypeDescriptor, portTypes: PortTypeRegistry): Map<string, PortTypeName | undefined> {
  const terms = new Map<string, PortTypeName | undefined>()
  for (const port of [...(blockType.inputs ?? []), ...dynamicPorts(node, blockType, INPUT_PORTS_KEY)]) {
    if (!terms.has(port.name)) terms.set(port.name, isGradableTerm(port.type, portTypes) ? port.type : undefined)
  }
  for (const name of node.passthrough ?? []) if (!terms.has(name)) terms.set(name, undefined)
  return new Map([...terms].filter(([name]) => mergesConfigKey(node, name)))
}

function addCanvasNames(names: Set<string>, node: WorkflowNode, side: 'inputs' | 'outputs', canvasPorts: CanvasPortNames): void {
  if (side === 'outputs') {
    for (const p of node.outputPorts ?? []) names.add(p.name)
    if (offersErrorOutput(node)) names.add(ERROR_OUTPUT_NAME)
    if (node.blockTypeId === WORKFLOW_INPUT_BLOCK_TYPE_ID) for (const n of canvasPorts.entry) names.add(n)
  } else if (node.blockTypeId === WORKFLOW_OUTPUT_BLOCK_TYPE_ID) {
    for (const n of canvasPorts.exit) names.add(n)
  }
}

function portNames(node: WorkflowNode, blockType: BlockTypeDescriptor | undefined, side: 'inputs' | 'outputs', canvasPorts: CanvasPortNames, trace: TraceCanvas): Set<string> {
  const names = tracedPassthrough(trace, node)
  addCanvasNames(names, node, side, canvasPorts)
  if (isBoundary(node)) return names
  for (const p of blockType?.[side] ?? []) names.add(p.name)
  for (const p of dynamicPorts(node, blockType, side === 'inputs' ? INPUT_PORTS_KEY : OUTPUT_PORTS_KEY)) names.add(p.name)
  return names
}

interface NodeCheck {
  readonly edges: WorkflowEdge[]
  readonly blockTypes: BlockTypeDescriptor[]
  readonly workflowOutputParams: readonly ExitPort[]
  readonly portTypes: PortTypeRegistry
  readonly resolveOutputType: (nodeId: string, portName: string) => PortTypeName | undefined
  readonly rules: readonly NodeValidationRule[]
  readonly signatureKnown: boolean
  readonly portsKnown: boolean
  readonly exitNoun: string
  readonly nodeLabel: (node: WorkflowNode) => string
  readonly bound: ReadonlyMap<string, BlockTypeDescriptor>
  readonly isFed: (node: WorkflowNode, port: string) => boolean
  readonly nodeIds: ReadonlySet<string>
}

function boundaryFindings(node: WorkflowNode, check: NodeCheck): ValidationFinding[] {
  const findings = undeclaredPortShapeFindings(node, NO_DECLARATIONS, node.blockTypeId)
  if (node.blockTypeId !== WORKFLOW_OUTPUT_BLOCK_TYPE_ID || !check.portsKnown) return findings
  const { exitNoun } = check
  for (const port of check.workflowOutputParams.filter((p) => p.isRequired && !check.isFed(node, p.name))) {
    findings.push({ code: 'required-input-unfed.exit', params: { exitNoun, portName: port.name, portLabel: port.displayName }, ruleId: 'required-input-unfed', nodeId: node.id, portName: port.name, message: `${exitNoun} '${port.displayName}' is not connected` })
  }
  return findings
}

function referenceFindings(node: WorkflowNode, label: string, reference: string | undefined, edges: readonly WorkflowEdge[]): ValidationFinding[] {
  if (!reference) return []
  if (edges.some((e) => e.targetNodeId === node.id && isActiveMapping(e, reference))) {
    return [{
      code: 'reference-input-mapped', ruleId: 'reference-input-mapped', nodeId: node.id, portName: reference,
      params: { nodeLabel: label, reference },
      message: `Node '${label}' takes the workflow it runs from its '${reference}' setting only; a mapping into it is refused`,
    }]
  }
  const value = own(node.configuration, reference)
  if (typeof value === 'string' && value !== '') return []
  return [{ code: 'node-ports-unresolved', ruleId: 'node-ports-unresolved', params: { nodeLabel: label, reference }, nodeId: node.id, message: `Node '${label}' names no workflow to run in '${reference}'` }]
}

function requiredInputFindings(node: WorkflowNode, blockType: BlockTypeDescriptor, label: string, reference: string | undefined, check: NodeCheck): ValidationFinding[] {
  const findings: ValidationFinding[] = []
  if (!check.portsKnown) return findings
  for (const port of [...(blockType.inputs ?? []), ...dynamicPorts(node, blockType, INPUT_PORTS_KEY)]) {
    if (!port.isRequired || port.name === reference || port.name === blockType.waitBoundFrom || check.isFed(node, port.name)) continue
    findings.push({ code: 'required-input-unfed', ruleId: 'required-input-unfed', params: { nodeLabel: label, portName: port.name, portLabel: port.displayName }, nodeId: node.id, portName: port.name, message: `Node '${label}' is missing required mapping for '${port.displayName}'` })
  }
  return findings
}

function nonPositiveBound(node: WorkflowNode, blockType: BlockTypeDescriptor, name: string, check: NodeCheck): boolean {
  const reads = check.edges
    .filter((e) => e.targetNodeId === node.id && feedsInput(e, name, check.nodeIds))
    .map((e) => readMapping(e.mappings[name] as VariableMapping))
  const literals = reads.flatMap((read) => (read.literal ? [read] : []))
  if (literals.length < reads.length) return false
  const value = literals[0] ? literals[0].value : own(node.configuration, name)
  const type = (blockType.inputs ?? []).find((p) => p.name === name)?.type
  if (type === undefined) return false
  return typeof value === 'number' && value <= 0 && check.portTypes.isLiteralOf(value, type as PortTypeName)
}

function waitBoundFindings(node: WorkflowNode, blockType: BlockTypeDescriptor, label: string, check: NodeCheck): ValidationFinding[] {
  const name = blockType.waitBoundFrom
  if (!name || !check.portsKnown) return []
  const fed = check.edges.some((e) => e.targetNodeId === node.id && feedsInput(e, name, check.nodeIds)) || isFedByConfigValue(node, name)
  if (fed && !nonPositiveBound(node, blockType, name, check)) return []
  const portLabel = (blockType.inputs ?? []).find((p) => p.name === name)?.displayName ?? name
  return [{
    code: 'wait-bound-required', ruleId: 'wait-bound-required', params: { nodeLabel: label, portName: name, portLabel }, nodeId: node.id, portName: name,
    message: `Node '${label}' waits with no bound: set '${portLabel}' to a number greater than zero`,
  }]
}

function branchNameFindings(node: WorkflowNode, blockType: BlockTypeDescriptor, label: string, signatureKnown: boolean): ValidationFinding[] {
  const findings: ValidationFinding[] = []
  if (!signatureKnown) return findings
  for (const branch of Object.keys(node.subCanvases ?? {})) {
    if ((blockType.subCanvasNames ?? []).includes(branch)) continue
    findings.push({ code: 'sub-canvas-name-unknown', ruleId: 'sub-canvas-name-unknown', params: { nodeLabel: label, branchName: branch }, nodeId: node.id, portName: branch, message: `Node '${label}' has a branch '${branch}' its block does not declare` })
  }
  return findings
}

function requiredConfigFindings(node: WorkflowNode, blockType: BlockTypeDescriptor, label: string): ValidationFinding[] {
  const findings: ValidationFinding[] = []
  for (const field of blockType.configurationSchema?.filter((f) => f.required) ?? []) {
    if (!isFilled(own(node.configuration, field.name))) {
      findings.push({ code: 'required-config-missing', ruleId: 'required-config-missing', params: { nodeLabel: label, fieldName: field.name, fieldLabel: field.label }, nodeId: node.id, portName: field.name, message: `Node '${label}' is missing required configuration field '${field.label}'` })
    }
  }
  return findings
}

type ConfigurationField = NonNullable<BlockTypeDescriptor['configurationSchema']>[number]

function fieldLiteralType(field: ConfigurationField, siteTerms: ReadonlyMap<string, PortTypeName | undefined>): string | undefined {
  if (siteTerms.has(field.name)) return siteTerms.get(field.name)
  return field.type === 'Int' ? 'Int' : field.type === 'Number' ? 'Number' : field.type === 'Boolean' ? 'Boolean' : 'String'
}

function configFieldFinding(
  node: WorkflowNode, label: string, field: ConfigurationField, siteTerms: ReadonlyMap<string, PortTypeName | undefined>, portTypes: PortTypeRegistry,
): ValidationFinding | undefined {
  const value = own(node.configuration, field.name)
  if (!isConfigured(value) || isExpressionText(value)) return undefined
  if (field.type === 'Enum') return value === '' ? undefined : enumLiteralFinding(node, label, field.name, field.allowedValues ?? [], value)
  const type = fieldLiteralType(field, siteTerms)
  if (type === undefined || portTypes.isLiteralOf(value, type as PortTypeName)) return undefined
  return {
    code: 'literal-port-value-invalid', ruleId: 'literal-port-value-invalid', nodeId: node.id, portName: field.name,
    params: { nodeLabel: label, portName: field.name, expectedType: type },
    message: `Node '${label}' has a value for '${field.name}' that cannot be read as ${type}.`,
  }
}

function siteLiteralFindings(
  node: WorkflowNode, blockType: BlockTypeDescriptor, label: string, siteTerms: ReadonlyMap<string, PortTypeName | undefined>, portTypes: PortTypeRegistry,
): ValidationFinding[] {
  const findings: ValidationFinding[] = []
  const fieldNames = new Set((blockType.configurationSchema ?? []).map((f) => f.name))
  for (const [name, type] of siteTerms) {
    const value = own(node.configuration, name)
    if (type === undefined || fieldNames.has(name) || !isConfigured(value) || isExpressionText(value)) continue
    if (!portTypes.isLiteralOf(value, type)) {
      findings.push({
        code: 'literal-port-value-invalid', ruleId: 'literal-port-value-invalid', nodeId: node.id, portName: name,
        params: { nodeLabel: label, portName: name, expectedType: String(type) },
        message: `Node '${label}' has a value for '${name}' that cannot be read as ${String(type)}.`,
      })
    }
  }
  return findings
}

function configurationLiteralFindings(node: WorkflowNode, blockType: BlockTypeDescriptor, label: string, check: NodeCheck): ValidationFinding[] {
  const findings: ValidationFinding[] = []
  const siteTerms = check.portsKnown ? configSiteTerms(node, blockType, check.portTypes) : new Map<string, PortTypeName | undefined>()
  for (const field of blockType.configurationSchema ?? []) {
    const finding = configFieldFinding(node, label, field, siteTerms, check.portTypes)
    if (finding) findings.push(finding)
  }
  findings.push(...siteLiteralFindings(node, blockType, label, siteTerms, check.portTypes))
  return findings
}

function resilienceFindings(node: WorkflowNode, label: string): ValidationFinding[] {
  const findings: ValidationFinding[] = []
  for (const [key, kind] of RESILIENCE) {
    const value = own(node.configuration, key)
    if (!isConfigured(value)) continue
    if (!readsAs(value, kind)) {
      findings.push({ code: 'resilience-config-invalid', ruleId: 'resilience-config-invalid', params: { nodeLabel: label, key, value: JSON.stringify(value), expectation: READS_AS[kind] }, nodeId: node.id, portName: key, message: `Node '${label}' has '${key}' set to ${JSON.stringify(value)}, which the engine cannot read as ${READS_AS[kind]}` })
    } else if (key === 'timeoutSeconds' && (value as number) > LONGEST_ENGINE_WAIT_SECONDS) {
      findings.push({ code: 'resilience-config-invalid.timeout-too-long', ruleId: 'resilience-config-invalid', params: { nodeLabel: label, key, value: String(value), maxSeconds: LONGEST_ENGINE_WAIT_SECONDS }, nodeId: node.id, portName: key, message: `Node '${label}' sets '${key}' to ${String(value)}, and the longest deadline the engine applies is ${LONGEST_ENGINE_WAIT_SECONDS} seconds (one day)` })
    }
  }
  return findings
}

function shadowedOutputFindings(node: WorkflowNode, blockType: BlockTypeDescriptor, label: string): ValidationFinding[] {
  const staticOutputNames = new Set((blockType.outputs ?? []).map((o) => o.name))
  return (node.outputPorts ?? []).filter((p) => staticOutputNames.has(p.name)).map((port) => ({
    code: 'declared-output-shadows-static', ruleId: 'declared-output-shadows-static', nodeId: node.id, portName: port.name,
    params: { nodeLabel: label, portName: port.name },
    message: `Node '${label}' declared output '${port.name}' shadows a static output — rename it to avoid collision`,
  }))
}

function nodeFindings(node: WorkflowNode, check: NodeCheck): ValidationFinding[] {
  const findings: ValidationFinding[] = []
  if (isBoundary(node) || check.bound.has(node.id)) findings.push(...errorPolicyFindings(node, check.nodeLabel(node)))
  if (isBoundary(node)) return [...findings, ...boundaryFindings(node, check)]

  const ownType = check.blockTypes.find((bt) => bt.blockTypeId === node.blockTypeId)
  const label = check.nodeLabel(node)
  findings.push(...runNodeRules(check.rules, { node, edges: check.edges, blockType: ownType, label, resolveOutputType: check.resolveOutputType, portTypes: check.portTypes }))
  const blockType = check.bound.get(node.id)
  if (!blockType) return findings

  const reference = blockType.runsWorkflowFrom || undefined
  findings.push(
    ...referenceFindings(node, label, reference, check.edges),
    ...requiredInputFindings(node, blockType, label, reference, check),
    ...waitBoundFindings(node, blockType, label, check),
    ...branchNameFindings(node, blockType, label, check.signatureKnown),
    ...requiredConfigFindings(node, blockType, label),
    ...configurationLiteralFindings(node, blockType, label, check),
    ...resilienceFindings(node, label),
    ...undeclaredPortShapeFindings(node, blockType, label),
    ...shadowedOutputFindings(node, blockType, label),
  )
  return findings
}

/** Per-node errors that block a save, as the compiler grades a node on this canvas: its required inputs, configuration,
 * declared outputs, reference input, resilience keys and branch names, the wires' port names, and the exit nodes. */
export function validateNodes(input: {
  nodes: WorkflowNode[]
  edges: WorkflowEdge[]
  blockTypes: BlockTypeDescriptor[]
  /** The ports this canvas's exit nodes take: the workflow's outputs on the root, the container's branch outputs below. */
  workflowOutputParams: readonly ExitPort[]
  portTypes: PortTypeRegistry
  /** The closed term the editor knows an output to have, or `undefined`; an unknown type is never graded against. */
  resolveOutputType: (nodeId: string, portName: string) => PortTypeName | undefined
  rules?: readonly NodeValidationRule[]
  /** False where the compiler holds no ports for this canvas: below a container it lacks or a branch it does not declare. */
  signatureKnown?: boolean
  /** When given, each wire's port names are checked against them and the nodes' own ports. */
  canvasPorts?: CanvasPortNames
  /** How a message names an exit port: 'Workflow output' on the root. */
  exitNoun?: string
  /** How a message names a node: pass `documentNodeLabels(definition, blockTypes)` over the whole document, so two nodes
   * called alike are told apart. Without it a node is named by its block's display name. */
  nodeLabel?: (node: WorkflowNode) => string
}): ValidationFinding[] {
  const { nodes, edges, blockTypes, workflowOutputParams, portTypes, resolveOutputType, rules = [] } = input
  const { signatureKnown = true, canvasPorts, exitNoun = 'Workflow output' } = input
  const nodeLabel = input.nodeLabel ?? documentNodeLabels({ nodes: [] }, blockTypes)
  const errors: ValidationFinding[] = []
  const nodeIds = new Set(nodes.map((n) => n.id))
  const bound = boundBlockTypes(nodes, blockTypes)
  const portsKnown = signatureKnown && canvasSorts({ nodes, edges })
  const isFed = (node: WorkflowNode, port: string) =>
    edges.some((e) => e.targetNodeId === node.id && feedsInput(e, port, nodeIds)) || isFedByConfigValue(node, port)

  const check: NodeCheck = { edges, blockTypes, workflowOutputParams, portTypes, resolveOutputType, rules, signatureKnown, portsKnown, exitNoun, nodeLabel, bound, isFed, nodeIds }
  for (const node of nodes) errors.push(...nodeFindings(node, check))

  if (portsKnown && canvasPorts) errors.push(...wirePortFindings(nodes, edges, nodeLabel, bound, canvasPorts, workflowOutputParams, portTypes))
  return errors
}

type PortDeclarations = Pick<BlockTypeDescriptor, 'hasDynamicPorts' | 'supportsDeclaredOutputs' | 'subCanvasNames'>
const NO_DECLARATIONS: PortDeclarations = {}

function undeclaredPortShapeFindings(node: WorkflowNode, blockType: PortDeclarations, label: string): ValidationFinding[] {
  const findings: ValidationFinding[] = []
  if (!blockType.hasDynamicPorts) {
    for (const key of [INPUT_PORTS_KEY, OUTPUT_PORTS_KEY]) {
      const text = own(node.configuration, key)
      if (typeof text !== 'string' || parseDynamicPorts(text).length === 0) continue
      findings.push({
        code: 'port-list-without-dynamic-ports', ruleId: 'port-list-without-dynamic-ports', nodeId: node.id, portName: key,
        params: { nodeLabel: label, key },
        message: `Node '${label}' holds a port list under '${key}', and its block declares no dynamic ports`,
      })
    }
  }
  const declared = node.outputPorts ?? []
  if (declared.length === 0) return findings
  if (!blockType.supportsDeclaredOutputs) {
    findings.push({
      code: 'declared-outputs-unsupported', ruleId: 'declared-outputs-unsupported', nodeId: node.id,
      params: { nodeLabel: label },
      message: `Node '${label}' declares outputs, and its block supports none`,
    })
    return findings
  }
  for (const port of declared) {
    for (const branch of Object.keys(port.sources ?? {})) {
      if ((blockType.subCanvasNames ?? []).includes(branch)) continue
      findings.push({
        code: 'declared-output-source-unknown', ruleId: 'declared-output-source-unknown', nodeId: node.id, portName: port.name,
        params: { nodeLabel: label, portName: port.name, branchName: branch },
        message: `Declared output '${port.name}' on node '${label}' takes a source from '${branch}', which is no branch of its block`,
      })
    }
  }
  return findings
}

function errorPolicyFindings(node: WorkflowNode, label: string): ValidationFinding[] {
  const findings: ValidationFinding[] = []
  if (own(node.configuration, 'errorPolicy') !== undefined) {
    const at = { ruleId: 'error-policy-in-configuration', nodeId: node.id, portName: 'errorPolicy', params: { nodeLabel: label } }
    if (isBoundary(node)) {
      findings.push({
        ...at, code: 'error-policy-in-configuration.boundary',
        message: `Node '${label}' keeps an error policy in its configuration, where the run never reads it, and an entry or exit node has none: remove the key`,
      })
    } else {
      findings.push({
        ...at, code: 'error-policy-in-configuration',
        message: `Node '${label}' keeps its error policy in its configuration, where the run never reads it: set the policy on the node instead`,
      })
    }
  }
  if (node.errorPolicy?.routeToErrorPort === true) {
    findings.push({
      code: 'error-policy-route-unread', ruleId: 'error-policy-route-unread', nodeId: node.id, portName: 'errorPolicy',
      params: { nodeLabel: label },
      message: `Node '${label}' sets 'routeToErrorPort', which no run reads: remove it. A node offers '_error' under EmitError alone`,
    })
  }
  return findings
}

interface WireCheck {
  readonly label: (node: WorkflowNode) => string
  readonly bound: ReadonlyMap<string, BlockTypeDescriptor>
  readonly canvasPorts: CanvasPortNames
  readonly workflowOutputParams: readonly ExitPort[]
  readonly portTypes: PortTypeRegistry
  readonly trace: TraceCanvas
}

function knowsPorts(bound: ReadonlyMap<string, BlockTypeDescriptor>, n: WorkflowNode): boolean {
  const blockType = bound.get(n.id)
  return !(blockType?.runsWorkflowFrom) && !hasMalformedStoredPortType(n, blockType)
}

function effectiveInputPort(target: WorkflowNode, inputName: string, wire: WireCheck): Pick<BlockPort, 'name' | 'type'> | undefined {
  if (target.blockTypeId === WORKFLOW_OUTPUT_BLOCK_TYPE_ID) return wire.workflowOutputParams.find((candidate) => candidate.name === inputName)
  if (isBoundary(target)) return undefined
  const targetType = wire.bound.get(target.id)
  return [...(targetType?.inputs ?? []), ...dynamicPorts(target, targetType, INPUT_PORTS_KEY)].find((candidate) => candidate.name === inputName)
}

function wireLiteralFinding(target: WorkflowNode, inputName: string, value: unknown, wire: WireCheck): ValidationFinding | undefined {
  const effectivePort = effectiveInputPort(target, inputName, wire)
  if (!effectivePort || isExpressionText(value)) return undefined
  if (isGradableTerm(effectivePort.type, wire.portTypes) && !wire.portTypes.isLiteralOf(value, effectivePort.type)) {
    const expectedType = String(effectivePort.type)
    return {
      code: 'literal-port-value-invalid', ruleId: 'literal-port-value-invalid', nodeId: target.id, portName: inputName,
      params: { nodeLabel: wire.label(target), portName: inputName, expectedType },
      message: `Node '${wire.label(target)}' has a value for '${inputName}' that cannot be read as ${expectedType}.`,
    }
  }
  if (value === '') return undefined
  const enumField = wire.bound.get(target.id)?.configurationSchema?.find((f) => f.type === 'Enum' && f.name === inputName)
  return enumField ? enumLiteralFinding(target, wire.label(target), inputName, enumField.allowedValues ?? [], value) : undefined
}

function unknownOutputFinding(e: WorkflowEdge, source: WorkflowNode, outputName: string, label: (node: WorkflowNode) => string): ValidationFinding {
  return {
    code: 'wire-port-unknown.output', ruleId: 'wire-port-unknown', params: { nodeLabel: label(source), portName: outputName, edgeId: e.id ?? '' }, nodeId: source.id, portName: outputName, edgeId: e.id,
    message: `Node '${label(source)}' has no output '${outputName}' for connection '${e.id ?? ''}' to map`,
  }
}

function unknownInputFinding(e: WorkflowEdge, target: WorkflowNode, inputName: string, label: (node: WorkflowNode) => string): ValidationFinding {
  return {
    code: 'wire-port-unknown.input', ruleId: 'wire-port-unknown', params: { nodeLabel: label(target), portName: inputName, edgeId: e.id ?? '' }, nodeId: target.id, portName: inputName, edgeId: e.id,
    message: `Node '${label(target)}' has no input '${inputName}' for connection '${e.id ?? ''}' to feed`,
  }
}

interface WireEnds {
  readonly source: WorkflowNode
  readonly target: WorkflowNode
  readonly outputs: ReadonlySet<string> | undefined
  readonly inputs: ReadonlySet<string> | undefined
}

function mappingWireFindings(e: WorkflowEdge, inputName: string, mapping: WorkflowEdge['mappings'][string], ends: WireEnds, wire: WireCheck): ValidationFinding[] {
  const findings: ValidationFinding[] = []
  const { source, target, outputs, inputs } = ends
  const read = readMapping(mapping)
  if (read.literal && inputs) {
    const literal = wireLiteralFinding(target, inputName, read.value, wire)
    if (literal) findings.push(literal)
  }
  if (outputs && !read.literal && !outputs.has(read.source)) findings.push(unknownOutputFinding(e, source, read.source, wire.label))
  if (inputs && !inputs.has(inputName)) findings.push(unknownInputFinding(e, target, inputName, wire.label))
  return findings
}

function edgeWireFindings(e: WorkflowEdge, source: WorkflowNode, target: WorkflowNode, wire: WireCheck): ValidationFinding[] {
  const findings: ValidationFinding[] = []
  const { bound } = wire
  const outputs = knowsPorts(bound, source) ? portNames(source, bound.get(source.id), 'outputs', wire.canvasPorts, wire.trace) : undefined
  const inputs = knowsPorts(bound, target) ? portNames(target, bound.get(target.id), 'inputs', wire.canvasPorts, wire.trace) : undefined
  for (const [inputName, mapping] of Object.entries(e.mappings ?? {})) {
    if (isActiveMapping(e, inputName)) findings.push(...mappingWireFindings(e, inputName, mapping, { source, target, outputs, inputs }, wire))
  }
  return findings
}

function wirePortFindings(
  nodes: readonly WorkflowNode[],
  edges: readonly WorkflowEdge[],
  label: (node: WorkflowNode) => string,
  bound: ReadonlyMap<string, BlockTypeDescriptor>,
  canvasPorts: CanvasPortNames,
  workflowOutputParams: readonly ExitPort[],
  portTypes: PortTypeRegistry,
): ValidationFinding[] {
  const findings: ValidationFinding[] = []
  const byId = new Map(nodes.map((n) => [n.id, n]))
  const wire: WireCheck = { label, bound, canvasPorts, workflowOutputParams, portTypes, trace: { nodes, edges, bound, entryPorts: canvasPorts.entry } }
  for (const e of edges) {
    const source = byId.get(e.sourceNodeId)
    const target = byId.get(e.targetNodeId)
    if (!source || !target) continue
    if (!(isBoundary(source) || bound.has(source.id)) || !(isBoundary(target) || bound.has(target.id))) continue
    findings.push(...edgeWireFindings(e, source, target, wire))
  }
  return findings
}
