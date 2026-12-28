import type { MouseEvent as ReactMouseEvent } from 'react'
import { memo, useId, useMemo } from 'react'
import type { BlockTypeDescriptor, PortTermDisplay, WorkflowNode } from '@reeve-iot/workflow-core'
import {
  ERROR_OUTPUT_NAME,
  WORKFLOW_INPUT_BLOCK_TYPE_ID,
  WORKFLOW_OUTPUT_BLOCK_TYPE_ID,
  displayPortTerm,
  draftAnalysisFreshness,
  indexDraftAnalysis,
  useWorkflowEditorStore,
  visibleNodeName,
} from '@reeve-iot/workflow-core'
import type { EditorColors } from '../theme/editorColors.js'
import { useEditorColors } from '../theme/editorColors.js'
import { NODE_HEADER_HEIGHT, NODE_ITEM_HEIGHT, NODE_WIDTH } from './geometry.js'
import { PORT_RADIUS, PORT_STROKE_WIDTH } from './portGeometry.js'
import { PORT_LABEL_FONT_SIZE, PORT_LABEL_INSET, fitTitle, layoutFittedPortLabelRow } from './portLabelLayout.js'
import type { NodeDiffKind, NodeHighlight, NodeRunStatus } from './highlights.js'
import type { DrawnPort } from './drawnPorts.js'
import { drawnPortsOf } from './drawnPorts.js'
import { useNodePorts } from './nodePorts.js'
import { useGraphTopology } from './graphTopology.js'
import type { DescribeUnavailableBlock, UnavailableBlockText } from './unavailableBlock.js'
import { unavailableBlockText } from './unavailableBlock.js'

const BUTTON_HEIGHT = 28
const BUTTON_GAP = 4
const BUTTONS_PADDING_TOP = 8
const TITLE_X = 12
const TITLE_FONT_SIZE = 13
const BADGE_CENTER_INSET = 14
const BADGE_RADIUS = 10
const BADGE_GAP = 4

const titleRoomOf = (hasBadge: boolean) =>
  NODE_WIDTH - TITLE_X - (hasBadge ? BADGE_CENTER_INSET + BADGE_RADIUS + BADGE_GAP : TITLE_X)

const typeSuffix = (display: PortTermDisplay | undefined): string => (display === undefined ? '' : ` (${display.text})`)

/** The virtual output a node grows under the EmitError policy, core's ERROR_OUTPUT_NAME. */
export const ERROR_PORT_NAME = ERROR_OUTPUT_NAME

export interface BlockNodeProps {
  node: WorkflowNode
  isSelected: boolean
  isConnecting: boolean
  /** Every callback names the node, so a canvas can pass one stable handler to all of its nodes. */
  onDragStart: (event: ReactMouseEvent, nodeId: string) => void
  onConnectionStart: (nodeId: string, x: number, y: number) => void
  onConnectionEnd: (nodeId: string) => void
  onSelect: (nodeId: string) => void
  highlight?: NodeHighlight
  diffHighlight?: NodeDiffKind
  readOnly?: boolean
  isBreakpoint?: boolean
  isPausedHere?: boolean
  /** Draws a transient ring, for locating the block a validation finding points at. */
  isFlashing?: boolean
  /** Bumped per request so the pulse replays when the same node is asked for twice. */
  flashKey?: number
  entryNodeLabel?: string
  exitNodeLabel?: string
  /** The host's wording for a node whose block type is not in the catalogue, drawn as a placeholder in its place. */
  describeUnavailableBlock?: DescribeUnavailableBlock
}

type BodyPointer = {
  onClick: (event: ReactMouseEvent) => void
  onMouseDown: (event: ReactMouseEvent) => void
  onMouseUp: (event: ReactMouseEvent) => void
}

const DIFF_STROKE_KEYS: Record<NodeDiffKind, keyof EditorColors> = { added: 'ok', removed: 'danger', modified: 'warn' }
const RUN_STROKE_KEYS: Record<NodeRunStatus, keyof EditorColors> = { running: 'warn', success: 'ok', error: 'danger' }

const portY = (index: number) => NODE_HEADER_HEIGHT + (index + 0.5) * NODE_ITEM_HEIGHT + 4

const anchorColor = (c: EditorColors, isEntry: boolean, isExit: boolean, otherwise: string): string =>
  isEntry ? c.headerInput : isExit ? c.headerOutput : otherwise

const headerColorOf = (c: EditorColors, isSelected: boolean, isEntry: boolean, isExit: boolean): string =>
  isSelected ? c.selected : anchorColor(c, isEntry, isExit, c.nodeHeader)

const diffStrokeOf = (c: EditorColors, diff: NodeDiffKind | undefined): string | null => {
  const key = diff && DIFF_STROKE_KEYS[diff]
  return key ? c[key] : null
}

const runStrokeOf = (c: EditorColors, status: NodeRunStatus | undefined): string | null => {
  const key = status && RUN_STROKE_KEYS[status]
  return key ? c[key] : null
}

interface OutlineInput {
  isSelected: boolean
  isEntry: boolean
  isExit: boolean
  isUnavailable: boolean
  highlight: NodeHighlight | undefined
  diffHighlight: NodeDiffKind | undefined
}

const outlineStrokeOf = (c: EditorColors, o: OutlineInput): string =>
  (o.isSelected ? c.selected : null) ??
  diffStrokeOf(c, o.diffHighlight) ??
  runStrokeOf(c, o.highlight?.status) ??
  (o.isUnavailable ? c.danger : anchorColor(c, o.isEntry, o.isExit, c.nodeStroke))

const nodeTitleOf = (
  o: { isEntry: boolean; isExit: boolean; entryNodeLabel: string; exitNodeLabel: string },
  unavailable: UnavailableBlockText | undefined,
  node: WorkflowNode,
  blockTypes: readonly BlockTypeDescriptor[],
): string => {
  if (o.isEntry) return o.entryNodeLabel
  if (o.isExit) return o.exitNodeLabel
  if (unavailable !== undefined && node.displayName === undefined) return unavailable.title
  return visibleNodeName(node, blockTypes)
}

const nodeTooltipOf = (name: string | undefined, typeName: string, tooltip: string): string =>
  name === undefined ? tooltip : [`${name}\n${typeName}`, tooltip].filter(Boolean).join('\n\n')

const tooltipOf = (unavailable: UnavailableBlockText | undefined, highlight: NodeHighlight | undefined): string =>
  [
    unavailable?.reason ?? null,
    highlight?.inputsJson ? `Inputs:\n${highlight.inputsJson}` : null,
    highlight?.outputsJson ? `Outputs:\n${highlight.outputsJson}` : null,
  ]
    .filter(Boolean)
    .join('\n\n')

const labelHint = (label: string | undefined, display: PortTermDisplay | undefined, tooltip: string): string =>
  [[label, ...(display?.findings ?? [])].join('\n'), tooltip].filter(Boolean).join('\n\n')

const termAttributes = (display: PortTermDisplay | undefined) => display === undefined ? {} : {
  'data-term-knowledge': display.knowledge,
  'data-analysis': display.knowledge === 'declared' ? 'none' : display.stale ? 'stale' : 'current',
}

const termLabelStyle = (display: PortTermDisplay | undefined) => ({
  fontSize: PORT_LABEL_FONT_SIZE,
  ...(display?.stale === true ? { fontStyle: 'italic', opacity: 0.7 } : {}),
})

const labelText = (labels: string[], names: string[], index: number) => {
  const full = labels[index]
  const name = names[index]
  return full === undefined || name === undefined ? undefined : { full, name }
}

const nodeHeightOf = (portCount: number, subCanvasCount: number, hasReason: boolean) => {
  const portsHeight = Math.max(1, portCount) * NODE_ITEM_HEIGHT + 8
  const buttonsHeight = subCanvasCount > 0
    ? BUTTONS_PADDING_TOP + subCanvasCount * BUTTON_HEIGHT + (subCanvasCount - 1) * BUTTON_GAP + 8
    : 0
  const reasonHeight = hasReason ? NODE_ITEM_HEIGHT : 0
  return {
    buttonsHeight,
    nodeHeight: NODE_HEADER_HEIGHT + portsHeight + buttonsHeight + reasonHeight,
    portsEndY: NODE_HEADER_HEIGHT + portsHeight,
  }
}

interface BodyPointerInput {
  nodeId: string
  isConnecting: boolean
  isUnavailable: boolean
  onDragStart: (event: ReactMouseEvent, nodeId: string) => void
  onConnectionEnd: (nodeId: string) => void
  onSelect: (nodeId: string) => void
}

const bodyPointerOf = (o: BodyPointerInput): BodyPointer => ({
  onClick: (event) => {
    event.stopPropagation()
    o.onSelect(o.nodeId)
  },
  onMouseDown: (event) => {
    if (event.button !== 0) return
    event.preventDefault()
    o.onDragStart(event, o.nodeId)
  },
  onMouseUp: (event) => {
    if (o.isConnecting && !o.isUnavailable) {
      event.stopPropagation()
      o.onConnectionEnd(o.nodeId)
    }
  },
})

interface PortRowProps {
  nodeId: string
  nodeTitle: string
  colors: EditorColors
  clipId: string
  bodyPointer: BodyPointer
  connectable: boolean
  port: DrawnPort
  index: number
  term: PortTermDisplay | undefined
  hint: string
  rowText: string | undefined
}

function InputPortRow({
  nodeId, nodeTitle, colors: c, clipId, bodyPointer, connectable, port, index, term, hint, rowText,
  isExit, isConnecting, onConnectionEnd,
}: PortRowProps & { isExit: boolean; isConnecting: boolean; onConnectionEnd: (nodeId: string) => void }) {
  return (
    <g>
      <circle
        cx={0} cy={portY(index)} r={PORT_RADIUS}
        data-testid={`workflow-port-${nodeId}-input-${port.name}`}
        aria-label={`${nodeTitle} input ${port.displayName}`}
        fill={c.nodeFill} stroke={isExit ? c.headerOutput : c.nodeStroke} strokeWidth={PORT_STROKE_WIDTH}
        onMouseUp={(event) => {
          if (!connectable || !isConnecting || event.button !== 0) return
          event.stopPropagation()
          onConnectionEnd(nodeId)
        }}
        style={{ cursor: 'crosshair' }}
      />
      <g {...bodyPointer} style={{ cursor: 'grab' }}>
        <title>{hint}</title>
        <text
          x={PORT_LABEL_INSET} y={portY(index) + 5}
          clipPath={`url(#port-in-clip-${clipId}-${index})`}
          data-testid={`workflow-port-label-${nodeId}-input-${port.name}`}
          {...termAttributes(term)}
          fill={term?.knowledge === 'refused' ? c.danger : c.textDim}
          style={termLabelStyle(term)}
        >
          {rowText}
        </text>
      </g>
    </g>
  )
}

function OutputPortRow({
  nodeId, nodeTitle, colors: c, clipId, bodyPointer, connectable, port, index, term, hint, rowText,
  isEntry, position, onConnectionStart,
}: PortRowProps & {
  isEntry: boolean
  position: WorkflowNode['position']
  onConnectionStart: (nodeId: string, x: number, y: number) => void
}) {
  const isErrorPort = port.name === ERROR_PORT_NAME
  return (
    <g>
      <circle
        cx={NODE_WIDTH} cy={portY(index)} r={PORT_RADIUS}
        data-testid={`workflow-port-${nodeId}-output-${port.name}`}
        aria-label={`${nodeTitle} output ${port.displayName}`}
        fill={c.nodeFill} stroke={isErrorPort ? c.danger : anchorColor(c, isEntry, false, c.nodeStroke)} strokeWidth={PORT_STROKE_WIDTH}
        onMouseDown={(event) => {
          if (!connectable || event.button !== 0) return
          event.stopPropagation()
          event.preventDefault()
          onConnectionStart(nodeId, position.x + NODE_WIDTH, position.y + portY(index))
        }}
        style={{ cursor: 'crosshair' }}
      />
      <g {...bodyPointer} style={{ cursor: 'grab' }}>
        <title>{hint}</title>
        <text
          x={NODE_WIDTH - PORT_LABEL_INSET} y={portY(index) + 5} textAnchor="end"
          clipPath={`url(#port-out-clip-${clipId}-${index})`}
          data-testid={`workflow-port-label-${nodeId}-output-${port.name}`}
          {...termAttributes(term)}
          fill={isErrorPort || term?.knowledge === 'refused' ? c.danger : c.textDim}
          style={termLabelStyle(term)}
        >
          {rowText}
        </text>
      </g>
    </g>
  )
}

function PortClipPaths({ labelRows, inputs, outputs, clipId, nodeHeight }: {
  labelRows: ReturnType<typeof layoutFittedPortLabelRow>[]
  inputs: DrawnPort[]
  outputs: DrawnPort[]
  clipId: string
  nodeHeight: number
}) {
  return (
    <defs>
      {labelRows.slice(0, inputs.length).map((row, index) => (
        <clipPath key={`in-${inputs[index]?.name}`} id={`port-in-clip-${clipId}-${index}`}>
          <rect x={0} y={0} width={row.inputEnd} height={nodeHeight} />
        </clipPath>
      ))}
      <clipPath id={`node-clip-${clipId}`}>
        <rect x={0} y={0} width={NODE_WIDTH - 12} height={nodeHeight} />
      </clipPath>
      {labelRows.slice(0, outputs.length).map((row, index) => (
        <clipPath key={`out-${outputs[index]?.name}`} id={`port-out-clip-${clipId}-${index}`}>
          <rect x={row.outputStart} y={0} width={NODE_WIDTH - row.outputStart} height={nodeHeight} />
        </clipPath>
      ))}
    </defs>
  )
}

function FlashRing({ colors: c, nodeHeight }: { colors: EditorColors; nodeHeight: number }) {
  return (
    <rect
      data-testid="node-flash-ring"
      x={-5} y={-5} width={NODE_WIDTH + 10} height={nodeHeight + 10} rx={12} ry={12}
      fill="none" stroke={c.info} strokeWidth={3} pointerEvents="none"
    >
      <animate attributeName="opacity" values="0;1;0;1;0;1;0" dur="1.1s" repeatCount="1" fill="freeze" />
    </rect>
  )
}

function NodeHeader({ color, textColor, title, clipId }: { color: string; textColor: string; title: string; clipId: string | undefined }) {
  return (
    <>
      <rect width={NODE_WIDTH} height={NODE_HEADER_HEIGHT} rx={8} ry={8} fill={color} style={{ pointerEvents: 'none' }} />
      <rect y={NODE_HEADER_HEIGHT - 8} width={NODE_WIDTH} height={8} fill={color} style={{ pointerEvents: 'none' }} />
      <text
        x={TITLE_X} y={26} fill={textColor} clipPath={clipId === undefined ? undefined : `url(#${clipId})`}
        style={{ fontSize: TITLE_FONT_SIZE, fontWeight: 'bold', pointerEvents: 'none' }}
      >
        {title}
      </text>
    </>
  )
}

function SubCanvasBadge({ colors: c }: { colors: EditorColors }) {
  return (
    <g style={{ pointerEvents: 'none' }}>
      <circle cx={NODE_WIDTH - BADGE_CENTER_INSET} cy={14} r={BADGE_RADIUS} fill={c.warn} />
      <text x={NODE_WIDTH - BADGE_CENTER_INSET} y={18} textAnchor="middle" fill={c.nodeFill} style={{ fontSize: 10, fontWeight: 'bold' }}>⊡</text>
    </g>
  )
}

function ExecutionMarker({ colors: c, isPausedHere }: { colors: EditorColors; isPausedHere: boolean }) {
  return (
    <circle
      cx={-6} cy={14} r={6}
      fill={isPausedHere ? c.warn : c.danger} stroke={c.nodeFill} strokeWidth={1.5}
      style={{ pointerEvents: 'none' }}
      aria-label={isPausedHere ? 'Paused here' : 'Breakpoint'}
    />
  )
}

function UnavailableReason({ colors: c, nodeId, clipId, y, reason }: {
  colors: EditorColors
  nodeId: string
  clipId: string
  y: number
  reason: string
}) {
  return (
    <text
      x={12} y={y}
      clipPath={`url(#node-clip-${clipId})`}
      data-testid={`workflow-node-unavailable-${nodeId}`}
      fill={c.danger} style={{ fontSize: 11, pointerEvents: 'none' }}
    >
      {reason}
    </text>
  )
}

function SubCanvasButtons({ colors: c, nodeId, names, portsEndY, enterSubCanvas }: {
  colors: EditorColors
  nodeId: string
  names: string[]
  portsEndY: number
  enterSubCanvas: (nodeId: string, canvasName: string) => void
}) {
  return (
    <>
      <line x1={8} y1={portsEndY} x2={NODE_WIDTH - 8} y2={portsEndY} stroke={c.nodeStroke} strokeWidth={1} style={{ pointerEvents: 'none' }} />
      {names.map((canvasName, index) => {
        const buttonY = portsEndY + BUTTONS_PADDING_TOP + index * (BUTTON_HEIGHT + BUTTON_GAP)
        return (
          <g key={canvasName} style={{ cursor: 'pointer' }}>
            <rect x={8} y={buttonY} width={NODE_WIDTH - 16} height={BUTTON_HEIGHT} rx={4} ry={4} fill={c.infoBg} stroke={c.infoBorder} strokeWidth={1} style={{ pointerEvents: 'none' }} />
            <text x={NODE_WIDTH / 2} y={buttonY + BUTTON_HEIGHT / 2 + 5} textAnchor="middle" fill={c.info} style={{ fontSize: 11, fontWeight: 500, pointerEvents: 'none' }}>
              ▶ Enter: {canvasName}
            </text>
            <rect
              x={8} y={buttonY} width={NODE_WIDTH - 16} height={BUTTON_HEIGHT} rx={4} ry={4} fill="transparent"
              data-subcanvas-entry={`${nodeId}:${canvasName}`}
              onClick={(event) => {
                event.stopPropagation()
                enterSubCanvas(nodeId, canvasName)
              }}
            />
          </g>
        )
      })}
    </>
  )
}

export const BlockNode = memo(function BlockNode({
  node,
  isSelected,
  isConnecting,
  onDragStart,
  onConnectionStart,
  onConnectionEnd,
  onSelect,
  highlight,
  diffHighlight,
  readOnly,
  isBreakpoint,
  isPausedHere,
  isFlashing,
  flashKey,
  entryNodeLabel = 'Workflow Input',
  exitNodeLabel = 'Workflow Output',
  describeUnavailableBlock,
}: BlockNodeProps) {
  const c = useEditorColors()
  const clipId = useId().replace(/[^A-Za-z0-9_-]/g, '')
  const { canvasStack, edges } = useGraphTopology()
  const blockTypes = useWorkflowEditorStore((s) => s.blockTypes)
  const workflowInputParams = useWorkflowEditorStore((s) => s.workflowInputParams)
  const workflowOutputParams = useWorkflowEditorStore((s) => s.workflowOutputParams)
  const enterSubCanvas = useWorkflowEditorStore((s) => s.enterSubCanvas)
  const analysis = useWorkflowEditorStore((s) => s.analysis)
  const revision = useWorkflowEditorStore((s) => s.revision)

  const isEntry = node.blockTypeId === WORKFLOW_INPUT_BLOCK_TYPE_ID
  const isExit = node.blockTypeId === WORKFLOW_OUTPUT_BLOCK_TYPE_ID
  const isSynthetic = isEntry || isExit

  const blockType = useMemo(
    () => (isSynthetic ? undefined : blockTypes.find((bt) => bt.blockTypeId === node.blockTypeId)),
    [blockTypes, node.blockTypeId, isSynthetic],
  )

  const hostPorts = useNodePorts(node, blockType)

  const analysisIndex = useMemo(() => indexDraftAnalysis(analysis), [analysis])
  const freshness = draftAnalysisFreshness(analysis, revision)
  const canvasPath = useMemo(() => canvasStack.map((f) => ({ nodeId: f.parentNodeId, branchName: f.subCanvasName })), [canvasStack])
  const termOf = (side: 'inputs' | 'outputs', port: DrawnPort): PortTermDisplay | undefined => {
    const analysed = analysisIndex.port(canvasPath, node.id, side, port.name)
    return displayPortTerm(port.type ?? analysed?.declared, analysed, freshness, analysisIndex.findings(canvasPath, node.id, port.name))
  }

  const unavailable = !isSynthetic && blockType === undefined ? unavailableBlockText(node, describeUnavailableBlock) : undefined
  const { inputs, outputs } = drawnPortsOf({
    node, isEntry, isSynthetic, blockType, blockTypes, canvasStack, edges, workflowInputParams, workflowOutputParams, hostPorts,
  })
  const isUnavailable = unavailable !== undefined
  const connectable = !readOnly && !isUnavailable

  const inputTerms = inputs.map((port) => termOf('inputs', port))
  const outputTerms = outputs.map((port) => termOf('outputs', port))
  const inputNames = inputs.map((port) => `${port.displayName}${port.isRequired ? '*' : ''}`)
  const outputNames = outputs.map((port) => port.displayName)
  const inputLabels = inputNames.map((name, index) => `${name}${typeSuffix(inputTerms[index])}`)
  const outputLabels = outputNames.map((name, index) => `${name}${typeSuffix(outputTerms[index])}`)
  const labelRows = Array.from({ length: Math.max(inputs.length, outputs.length) }, (_, index) =>
    layoutFittedPortLabelRow(labelText(inputLabels, inputNames, index), labelText(outputLabels, outputNames, index), NODE_WIDTH))

  const nodeTitle = nodeTitleOf({ isEntry, isExit, entryNodeLabel, exitNodeLabel }, unavailable, node, blockTypes)
  const ownName = isSynthetic ? undefined : node.displayName
  const subCanvasNames = isSynthetic ? [] : (blockType?.subCanvasNames ?? [])
  const hasSubCanvases = subCanvasNames.length > 0
  const { buttonsHeight, nodeHeight, portsEndY } = nodeHeightOf(Math.max(inputs.length, outputs.length), subCanvasNames.length, isUnavailable)

  const headerColor = headerColorOf(c, isSelected, isEntry, isExit)
  const headerTextColor = isSelected || isSynthetic ? c.nodeFill : c.text
  const outlineStroke = outlineStrokeOf(c, { isSelected, isEntry, isExit, isUnavailable, highlight, diffHighlight })
  const outlineStrokeWidth = isSelected || highlight?.status || diffHighlight || isSynthetic || isUnavailable ? 2 : 1

  const tooltip = tooltipOf(unavailable, highlight)
  const nodeTooltip = nodeTooltipOf(ownName, blockType?.displayName ?? node.blockTypeId, tooltip)
  const titleText = unavailable ? `⚠ ${nodeTitle}` : nodeTitle
  const titleRoom = titleRoomOf(hasSubCanvases)
  const titleClipId = ownName === undefined ? undefined : `title-clip-${clipId}`
  const bodyPointer = bodyPointerOf({ nodeId: node.id, isConnecting, isUnavailable, onDragStart, onConnectionEnd, onSelect })
  const inputRowTexts = labelRows.map((row) => row.input)
  const outputRowTexts = labelRows.map((row) => row.output)
  const portRow = (port: DrawnPort, index: number, terms: (PortTermDisplay | undefined)[], labels: string[], rowTexts: (string | undefined)[]): PortRowProps => ({
    nodeId: node.id,
    nodeTitle,
    colors: c,
    clipId,
    bodyPointer,
    connectable,
    port,
    index,
    term: terms[index],
    hint: labelHint(labels[index], terms[index], tooltip),
    rowText: rowTexts[index],
  })

  return (
    <g
      transform={`translate(${node.position.x}, ${node.position.y})`} data-testid={`workflow-node-${node.blockTypeId}`} data-node-id={node.id}
      data-unavailable={unavailable ? 'true' : undefined}
    >
      {nodeTooltip && <title>{nodeTooltip}</title>}
      <PortClipPaths labelRows={labelRows} inputs={inputs} outputs={outputs} clipId={clipId} nodeHeight={nodeHeight} />

      <rect
        data-testid={`workflow-node-body-${node.id}`}
        width={NODE_WIDTH}
        height={nodeHeight}
        rx={8}
        ry={8}
        fill={c.nodeFill}
        stroke={outlineStroke}
        strokeWidth={outlineStrokeWidth}
        strokeDasharray={unavailable ? '6 4' : undefined}
        {...bodyPointer}
        style={{ cursor: 'grab' }}
      />

      {isFlashing && <FlashRing key={flashKey} colors={c} nodeHeight={nodeHeight} />}

      {titleClipId !== undefined && (
        <clipPath id={titleClipId}>
          <rect x={TITLE_X} y={0} width={titleRoom} height={NODE_HEADER_HEIGHT} />
        </clipPath>
      )}
      <NodeHeader
        color={headerColor} textColor={headerTextColor} clipId={titleClipId}
        title={ownName === undefined ? titleText : fitTitle(titleText, titleRoom, TITLE_FONT_SIZE)}
      />

      {unavailable && (
        <UnavailableReason
          colors={c} nodeId={node.id} clipId={clipId} y={portsEndY + buttonsHeight + NODE_ITEM_HEIGHT / 2 + 4} reason={unavailable.reason}
        />
      )}

      {hasSubCanvases && <SubCanvasBadge colors={c} />}

      {(isBreakpoint || isPausedHere) && <ExecutionMarker colors={c} isPausedHere={Boolean(isPausedHere)} />}

      {inputs.map((input, index) => (
        <InputPortRow
          key={input.name}
          {...portRow(input, index, inputTerms, inputLabels, inputRowTexts)}
          isExit={isExit} isConnecting={isConnecting} onConnectionEnd={onConnectionEnd}
        />
      ))}

      {outputs.map((output, index) => (
        <OutputPortRow
          key={output.name}
          {...portRow(output, index, outputTerms, outputLabels, outputRowTexts)}
          isEntry={isEntry} position={node.position} onConnectionStart={onConnectionStart}
        />
      ))}

      {hasSubCanvases && (
        <SubCanvasButtons colors={c} nodeId={node.id} names={subCanvasNames} portsEndY={portsEndY} enterSubCanvas={enterSubCanvas} />
      )}
    </g>
  )
})
