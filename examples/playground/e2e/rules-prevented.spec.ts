import { readPortList, readStoredDefinitionText } from '@reeve-iot/workflow-core'
import { expect, test } from './support/fixtures'
import { saveWorkflowRequest } from './support/canvas'
import { openWorkflowSettings } from './support/settings'
import {
  addWorkflowParameter, closeMapping, createWorkflow, drawWire, dropBlock, latestVersionForName,
} from './support/rules'

test('the last Workflow Input cannot be removed @row:no-start-node', async ({ page, harness }) => {
  const name = await createWorkflow(page, harness.pageUrl, 'Prevent last entry')

  const input = page.getByTestId('workflow-node-WorkflowInput')
  await expect(input).toBeVisible()
  await input.click()
  await expect(page.getByTestId('workflow-canvas')).toBeFocused()
  await page.keyboard.press('Delete')
  await expect(input).toBeVisible()
  await expect(page.getByRole('button', { name: 'Publish', exact: true })).toBeEnabled()
  await saveWorkflowRequest(page)

  const version = await latestVersionForName(harness, name)
  const stored = readStoredDefinitionText(version.definitionJson)
  if (!stored.ok) throw new Error(`The saved definition cannot be read: ${JSON.stringify(stored.fault)}`)
  expect(stored.definition.nodes.filter((node) => node.blockTypeId === 'WorkflowInput')).toHaveLength(1)
})

test('invalid timeout is refused without replacing the last good value @row:resilience-config-invalid', async ({ page, harness }) => {
  const name = await createWorkflow(page, harness.pageUrl, 'Prevent invalid timeout')

  await dropBlock(page, 'WaitForDuration', 'Control Flow', { x: 0.4, y: 0.35 })
  const node = page.getByTestId('workflow-node-WaitForDuration')
  await expect(node).toBeVisible()
  await node.click({ position: { x: 20, y: 10 } })
  const timeout = page.getByRole('spinbutton', { name: 'Timeout (seconds)' })
  await expect(timeout).toBeVisible()
  await timeout.fill('3600')
  await timeout.press('Tab')
  await saveWorkflowRequest(page)
  await node.click({ position: { x: 20, y: 10 } })
  await expect(timeout).toBeVisible()
  await timeout.fill('86401')
  await timeout.press('Tab')
  await expect(page.getByText(/At most .* one day/)).toBeVisible()
  await saveWorkflowRequest(page)

  const version = await latestVersionForName(harness, name)
  const stored = readStoredDefinitionText(version.definitionJson)
  if (!stored.ok) throw new Error(`The saved definition cannot be read: ${JSON.stringify(stored.fault)}`)
  const savedNode = stored.definition.nodes.find((item) => item.blockTypeId === 'WaitForDuration')
  if (savedNode === undefined) throw new Error('The saved node is missing.')
  expect(savedNode.configuration['timeoutSeconds']).toBe(3600)
})

test('only declared sub-canvas names are offered @row:sub-canvas-name-unknown', async ({ page, harness }) => {
  const name = await createWorkflow(page, harness.pageUrl, 'Prevent unknown branch')
  await dropBlock(page, 'TryCatch', 'Control Flow', { x: 0.4, y: 0.35 })
  const tryCatch = page.getByTestId('workflow-node-TryCatch')
  const nodeId = await tryCatch.getAttribute('data-node-id')
  if (nodeId === null) throw new Error('The TryCatch node has no id.')
  await page.locator(`[data-subcanvas-entry="${nodeId}:Try"]`).click()
  await expect(page.getByRole('tab', { name: 'Try' })).toBeVisible()
  await expect(page.getByRole('tab', { name: 'Catch' })).toBeVisible()
  await expect(page.getByRole('tab', { name: 'Finally' })).toBeVisible()
  await expect(page.getByRole('tab', { name: 'Unknown' })).toHaveCount(0)
  await page.getByRole('button', { name: 'Main Workflow' }).click()
  await saveWorkflowRequest(page)

  const version = await latestVersionForName(harness, name)
  const stored = readStoredDefinitionText(version.definitionJson)
  if (!stored.ok) throw new Error(`The saved definition cannot be read: ${JSON.stringify(stored.fault)}`)
  const branchNode = stored.definition.nodes.find((item) => item.blockTypeId === 'TryCatch')
  if (branchNode === undefined) throw new Error('The saved TryCatch node is missing.')
  expect(Object.keys(branchNode.subCanvases ?? {})).toEqual(['Try'])
})

test('deleting a node removes its incident edge @row:edge-endpoint-unknown', async ({ page, harness }) => {
  const name = await createWorkflow(page, harness.pageUrl, 'Prevent dangling endpoint')
  await dropBlock(page, 'Expression', 'Control Flow', { x: 0.4, y: 0.35 })
  const node = page.getByTestId('workflow-node-Expression')
  const nodeId = await node.getAttribute('data-node-id')
  if (nodeId === null) throw new Error('The Expression node has no id.')
  await drawWire(page, page.getByTestId('workflow-port-__workflow_input__-output-__start__'), page.getByTestId(`workflow-port-${nodeId}-input-Expression`))
  await closeMapping(page, 'Cancel')
  await node.click({ position: { x: 20, y: 10 } })
  await page.keyboard.press('Delete')
  await expect(node).toHaveCount(0)
  await expect(page.getByTestId(`workflow-edge-__workflow_input__-${nodeId}`)).toHaveCount(0)
  await saveWorkflowRequest(page)

  const version = await latestVersionForName(harness, name)
  const stored = readStoredDefinitionText(version.definitionJson)
  if (!stored.ok) throw new Error(`The saved definition cannot be read: ${JSON.stringify(stored.fault)}`)
  expect(stored.definition.edges).toEqual([])
})

test('a second wire between the same two blocks is not added @row:canvas.edges#duplicate-pair @row:duplicate-edge-pair', async ({ page, harness }) => {
  const name = await createWorkflow(page, harness.pageUrl, 'Prevent duplicate wire')
  await dropBlock(page, 'Expression', 'Control Flow', { x: 0.4, y: 0.35 })
  const node = page.getByTestId('workflow-node-Expression')
  const nodeId = await node.getAttribute('data-node-id')
  if (nodeId === null) throw new Error('The Expression node has no id.')
  const from = page.getByTestId('workflow-port-__workflow_input__-output-__start__')
  const to = page.getByTestId(`workflow-port-${nodeId}-input-Expression`)
  await drawWire(page, from, to)
  await closeMapping(page, 'Cancel')
  await drawWire(page, from, to)
  await closeMapping(page, 'Cancel')
  await saveWorkflowRequest(page)

  const version = await latestVersionForName(harness, name)
  const stored = readStoredDefinitionText(version.definitionJson)
  if (!stored.ok) throw new Error(`The saved definition cannot be read: ${JSON.stringify(stored.fault)}`)
  expect(stored.definition.edges.filter((edge) => edge.sourceNodeId === '__workflow_input__' && edge.targetNodeId === nodeId)).toHaveLength(1)
})

test('malformed port types are not offered by the type select @row:port-type-malformed', async ({ page, harness }) => {
  const name = await createWorkflow(page, harness.pageUrl, 'Prevent malformed port type')
  await addWorkflowParameter(page, 'input', 'Value', 'Value')
  await openWorkflowSettings(page)
  const dialog = page.getByRole('dialog', { name: 'Workflow settings' })
  await dialog.getByRole('tab', { name: 'Inputs' }).click()
  const type = dialog.getByRole('combobox', { name: 'input 0 type' })
  await type.click()
  await expect(page.getByRole('option', { name: 'NotRegisteredType' })).toHaveCount(0)
  await page.getByRole('option', { name: 'String', exact: true }).click()
  await expect(page.locator('.MuiBackdrop-root')).toHaveCount(1)
  await dialog.getByRole('button', { name: 'Done' }).click()
  await expect(page.locator('.MuiBackdrop-root')).toHaveCount(0)
  await saveWorkflowRequest(page)

  const version = await latestVersionForName(harness, name)
  const read = readPortList(version.inputParametersJson ?? '', 'input')
  if (!read.ok) throw new Error(`The saved input signature cannot be read: ${JSON.stringify(read.fault)}`)
  expect(read.entries[0]?.['type']).toBe('String')
})

test('the literal JSON editor refuses null and stores no null mapping @row:port-type-unresolved', async ({ page, harness }) => {
  const name = await createWorkflow(page, harness.pageUrl, 'Prevent unresolved literal type')
  await dropBlock(page, 'Filter', 'Control Flow', { x: 0.4, y: 0.35 })
  const filterId = await page.getByTestId('workflow-node-Filter').getAttribute('data-node-id')
  if (filterId === null) throw new Error('The Filter node has no id.')
  await drawWire(
    page,
    page.getByTestId('workflow-port-__workflow_input__-output-__start__'),
    page.getByTestId(`workflow-port-${filterId}-input-Collection`),
  )
  await page.getByRole('combobox', { name: 'Collection mapping type' }).click()
  await page.getByRole('option', { name: 'Literal', exact: true }).click()
  await page.getByRole('textbox', { name: 'Collection literal' }).fill('null')
  await expect(page.getByText('null is not a literal value; use an expression instead')).toBeVisible()
  await expect(page.getByRole('button', { name: 'Save Mappings' })).toBeDisabled()
  await page.getByRole('button', { name: 'Cancel', exact: true }).click()
  await saveWorkflowRequest(page)
  const stored = await latestVersionForName(harness, name)
  const definition = readStoredDefinitionText(stored.definitionJson)
  if (!definition.ok) throw new Error(`Stored definition unreadable: ${JSON.stringify(definition.fault)}`)
  const edge = definition.definition.edges.find((item) => item.targetNodeId === filterId)
  expect(edge?.mappings).toEqual({})
})

test('reserved error policy config is not editable as node configuration @row:error-policy-in-configuration', async ({ page, harness }) => {
  const name = await createWorkflow(page, harness.pageUrl, 'Prevent error policy config')
  await dropBlock(page, 'Expression', 'Control Flow', { x: 0.4, y: 0.35 })
  await page.getByTestId('workflow-node-Expression').click({ position: { x: 20, y: 10 } })
  await page.getByText('Error Handling', { exact: true }).click()
  await page.getByRole('combobox', { name: 'Error Policy' }).click()
  await page.getByRole('option', { name: 'Continue With Default Output' }).click()
  await expect(page.locator('.MuiBackdrop-root')).toHaveCount(0)
  await expect(page.getByRole('textbox', { name: 'errorPolicy' })).toHaveCount(0)
  await saveWorkflowRequest(page)

  const version = await latestVersionForName(harness, name)
  const stored = readStoredDefinitionText(version.definitionJson)
  if (!stored.ok) throw new Error(`The saved definition cannot be read: ${JSON.stringify(stored.fault)}`)
  const node = stored.definition.nodes.find((item) => item.blockTypeId === 'Expression')
  if (node === undefined) throw new Error('The saved Expression node is missing.')
  expect(node.errorPolicy?.policy).toBe('ContinueWithDefault')
  expect(node.configuration['errorPolicy']).toBeUndefined()
})

test('routeToErrorPort is not offered by error policy controls @row:error-policy-route-unread', async ({ page, harness }) => {
  const name = await createWorkflow(page, harness.pageUrl, 'Prevent unread error route')
  await dropBlock(page, 'Expression', 'Control Flow', { x: 0.4, y: 0.35 })
  await page.getByTestId('workflow-node-Expression').click({ position: { x: 20, y: 10 } })
  await page.getByText('Error Handling', { exact: true }).click()
  await page.getByRole('combobox', { name: 'Error Policy' }).click()
  await page.getByRole('option', { name: 'Emit Error to Virtual Port' }).click()
  await expect(page.locator('.MuiBackdrop-root')).toHaveCount(0)
  await expect(page.getByRole('checkbox', { name: /route.*error/i })).toHaveCount(0)
  await saveWorkflowRequest(page)

  const version = await latestVersionForName(harness, name)
  const stored = readStoredDefinitionText(version.definitionJson)
  if (!stored.ok) throw new Error(`The saved definition cannot be read: ${JSON.stringify(stored.fault)}`)
  const node = stored.definition.nodes.find((item) => item.blockTypeId === 'Expression')
  if (node === undefined) throw new Error('The saved Expression node is missing.')
  expect(node.errorPolicy?.policy).toBe('EmitError')
  expect(node.errorPolicy?.routeToErrorPort).toBeUndefined()
})
