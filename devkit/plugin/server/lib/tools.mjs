import { randomUUID } from 'node:crypto'
import { readFileSync } from 'node:fs'
import { AzoaError, NOT_SIGNED_IN, signedCall } from './api.mjs'
import { matchRules } from './rules.mjs'

const templates = JSON.parse(readFileSync(new URL('../data/templates.json', import.meta.url), 'utf8')).templates
const UUID = /^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$/i

function uuid(value, name) {
  if (typeof value !== 'string' || !UUID.test(value)) throw new AzoaError(`${name} must be a UUID.`)
  return value
}

const uuidProperty = (description) => ({ type: 'string', description })

/** What a refusal means in the member's terms: rule id, sentence and fix for every message the validators produced. */
function explain(error) {
  return { refused: error.message, problems: matchRules(error.serverMessage) }
}

const tools = [
  {
    name: 'whoami',
    description: 'Show who is signed in to AZOA, the scopes the key holds, when it expires and whether the node is a test network.',
    inputSchema: { type: 'object', properties: {} },
    handler: (_args, context) => signedCall(context, 'GET', '/api/devkit/whoami'),
  },
  {
    name: 'list_templates',
    description: 'List the workflow templates, or pass id to get one template with its exact create payload.',
    inputSchema: { type: 'object', properties: { id: { type: 'string', description: 'Template id, e.g. invoice-and-payment.' } } },
    async handler({ id }) {
      if (id === undefined) return templates.map(({ id, name, outcome, complexity, rules }) => ({ id, name, outcome, complexity, rules }))
      const found = templates.find((template) => template.id === id)
      if (!found) throw new AzoaError(`No template "${id}". Call list_templates without an id to see them.`)
      return found
    },
  },
  {
    name: 'validate_workflow',
    description: 'Check a workflow draft. Pass body (the create payload; saves a new draft) or actionId (an existing draft). Problems come back as rule ids with the fix.',
    inputSchema: {
      type: 'object',
      properties: { body: { type: 'object', description: 'Workflow create payload: name, nodes, edges.' }, actionId: uuidProperty('An existing draft to re-check.') },
    },
    async handler({ body, actionId }, context) {
      try {
        if (body && typeof body === 'object') actionId = (await signedCall(context, 'POST', '/api/action', { body })).id
        const id = uuid(actionId, 'actionId')
        await signedCall(context, 'POST', `/api/action/${id}/validate`)
        return { valid: true, actionId: id, note: 'The graph is sound. Publishing runs further checks.' }
      } catch (error) {
        if (error instanceof AzoaError && error.serverMessage) return { valid: false, actionId, ...explain(error) }
        throw error
      }
    },
  },
  {
    name: 'preview_workflow',
    description: 'Read what starting a published workflow would do, and its published version hash. Show the member the entries before any run.',
    inputSchema: { type: 'object', properties: { actionId: uuidProperty('The workflow.') }, required: ['actionId'] },
    async handler({ actionId }, context) {
      const id = uuid(actionId, 'actionId')
      const manifest = await signedCall(context, 'GET', `/api/action/${id}/preview`)
      if (manifest?.publishedVersionHash) {
        const state = context.store.loadState()
        state.previews[id] = { hash: manifest.publishedVersionHash, at: new Date(context.now()).toISOString() }
        context.store.saveState(state)
      } else {
        manifest.note = 'No published version yet: publish the workflow before running it.'
      }
      return manifest
    },
  },
  {
    name: 'publish_workflow',
    description: 'Publish a draft after the member agrees. Refusals come back as rule ids with the fix.',
    inputSchema: { type: 'object', properties: { actionId: uuidProperty('The draft to publish.') }, required: ['actionId'] },
    async handler({ actionId }, context) {
      const id = uuid(actionId, 'actionId')
      try {
        return { published: true, action: await signedCall(context, 'POST', `/api/action/${id}/publish`) }
      } catch (error) {
        if (error instanceof AzoaError && error.serverMessage) return { published: false, ...explain(error) }
        throw error
      }
    },
  },
  {
    name: 'run_workflow',
    description: 'Start a test run. Needs the previewHash from preview_workflow of this same workflow and agreed:true, which you may set only after the member has seen the preview and said yes. Retrying reuses the saved idempotency key; pass a new idempotencyKey to start a separate run.',
    inputSchema: {
      type: 'object',
      properties: {
        actionId: uuidProperty('The published workflow.'),
        previewHash: { type: 'string', description: 'publishedVersionHash from preview_workflow.' },
        agreed: { type: 'boolean', description: 'true only when the member explicitly agreed to the preview.' },
        idempotencyKey: { type: 'string', description: 'Optional, 1-200 characters. Omit to use the saved key for this workflow version.' },
      },
      required: ['actionId', 'previewHash', 'agreed'],
    },
    async handler({ actionId, previewHash, agreed, idempotencyKey }, context) {
      const id = uuid(actionId, 'actionId')
      // Consent gate: the member's yes is a tool input the skill must obtain, never a default.
      if (agreed !== true) throw new AzoaError('Not started: the member has not agreed. Show them the preview and set agreed:true only after they say yes.')
      const state = context.store.loadState()
      // Hash gate: the hash must be the one a preview_workflow call of this workflow recorded.
      if (typeof previewHash !== 'string' || state.previews[id]?.hash !== previewHash) {
        throw new AzoaError('Not started: no matching preview. Call preview_workflow for this workflow and pass its publishedVersionHash as previewHash.')
      }
      const intent = `${id}:${previewHash}`
      const key = idempotencyKey ?? state.intents[intent]?.idempotencyKey ?? `azoa-devkit-${randomUUID()}`
      if (key.length < 1 || key.length > 200) throw new AzoaError('idempotencyKey must be 1-200 characters.')
      // Persist before sending so a lost response is retried with the same key, not a second run.
      state.intents[intent] = { idempotencyKey: key, at: new Date(context.now()).toISOString() }
      context.store.saveState(state)
      const query = `acknowledgeEconomicEffects=true&expectedPublishedHash=${encodeURIComponent(previewHash)}`
      const run = await signedCall(context, 'POST', `/api/action/${id}/start-workflow?${query}`, { headers: { 'idempotency-key': key } })
      return { run, idempotencyKey: key, note: 'This is a run identity, not proof the steps finished. Call read_run.' }
    },
  },
  {
    name: 'continue_run',
    description: 'Move a run that is waiting for a manual step on to the next step.',
    inputSchema: {
      type: 'object',
      properties: { runId: uuidProperty('The run.'), fromNodeId: uuidProperty('The waiting step id, from read_run.') },
      required: ['runId', 'fromNodeId'],
    },
    handler: ({ runId, fromNodeId }, context) =>
      signedCall(context, 'POST', `/api/action/runs/${uuid(runId, 'runId')}/advance`, { body: { fromNodeId: uuid(fromNodeId, 'fromNodeId') } }),
  },
  {
    name: 'send_signal',
    description: 'Deliver a signal to a run that is waiting for one.',
    inputSchema: {
      type: 'object',
      properties: { runId: uuidProperty('The run.'), gateId: { type: 'string', description: 'The waiting step id or gate name.' }, payload: { type: 'string' } },
      required: ['runId', 'gateId'],
    },
    handler: ({ runId, gateId, payload }, context) => {
      if (typeof gateId !== 'string' || !gateId.trim()) throw new AzoaError('gateId is required.')
      return signedCall(context, 'POST', `/api/action/runs/${uuid(runId, 'runId')}/signal`, { body: { gateId, payload: payload ?? null } })
    },
  },
  {
    name: 'read_run',
    description: 'Read a run: its status and, by default, each step\'s outcome. Poll gently.',
    inputSchema: {
      type: 'object',
      properties: { runId: uuidProperty('The run.'), includeSteps: { type: 'boolean', description: 'Default true.' } },
      required: ['runId'],
    },
    async handler({ runId, includeSteps = true }, context) {
      const id = uuid(runId, 'runId')
      const run = await signedCall(context, 'GET', `/api/action/runs/${id}`)
      return includeSteps ? { run, steps: await signedCall(context, 'GET', `/api/action/runs/${id}/execution-state`) } : { run }
    },
  },
]

export const toolList = tools.map(({ name, description, inputSchema }) => ({ name, description, inputSchema }))

/** Run a tool by name. Returns { text, isError }; the caller scrubs. */
export async function callTool(name, args, context) {
  const tool = tools.find((candidate) => candidate.name === name)
  if (!tool) return { text: `Unknown tool: ${name}`, isError: true }
  if (!context.store.loadSession()) return { text: NOT_SIGNED_IN, isError: true }
  try {
    const value = await tool.handler(args ?? {}, context)
    return { text: JSON.stringify(value, null, 2), isError: false }
  } catch (error) {
    if (error instanceof AzoaError) {
      const problems = error.serverMessage ? matchRules(error.serverMessage) : []
      return { text: problems.length ? JSON.stringify({ refused: error.message, problems }, null, 2) : error.message, isError: true }
    }
    return { text: `Something went wrong: ${error?.message ?? error}`, isError: true }
  }
}
