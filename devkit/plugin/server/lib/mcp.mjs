import readline from 'node:readline'
import { scrub } from './scrub.mjs'
import { callTool, toolList } from './tools.mjs'

const SUPPORTED_VERSIONS = ['2025-11-25', '2025-06-18', '2025-03-26', '2024-11-05']
const ELICIT_TIMEOUT_MS = 120_000

const isObject = (value) => value !== null && typeof value === 'object' && !Array.isArray(value)

/** Form-mode elicitation: an empty `elicitation` capability means form only (spec 2025-11-25, client/elicitation). */
function supportsFormElicitation(capabilities) {
  const declared = capabilities?.elicitation
  return isObject(declared) && (Object.keys(declared).length === 0 || isObject(declared.form))
}

/** Minimal MCP stdio server: newline-delimited JSON-RPC, tools only, plus server-to-client elicitation. See mcp-server/AGENTS.md section protocol. */
export function serve({ input, output, context, elicitTimeoutMs = ELICIT_TIMEOUT_MS }) {
  const send = (message) => output.write(`${scrub(JSON.stringify(message))}\n`)
  const reply = (id, result) => send({ jsonrpc: '2.0', id, result })
  const fail = (id, code, message) => send({ jsonrpc: '2.0', id, error: { code, message } })

  let clientCapabilities = {}
  let nextRequestId = 1
  const waiting = new Map()

  /** What tools may ask the human directly, when the client can show it. */
  const channel = {
    get elicitationSupported() { return supportsFormElicitation(clientCapabilities) },
    /** Server-to-client request correlated by id; a timeout, cancel or error all count as "not confirmed". */
    elicit(message) {
      return new Promise((resolve) => {
        const id = `azoa-${nextRequestId++}`
        const timer = setTimeout(() => { waiting.delete(id); resolve({ action: 'cancel' }) }, elicitTimeoutMs)
        waiting.set(id, { resolve, timer })
        send({
          jsonrpc: '2.0', id, method: 'elicitation/create',
          params: { message, requestedSchema: { type: 'object', properties: { confirm: { type: 'boolean', title: 'I confirm', default: false } }, required: ['confirm'] } },
        })
      })
    },
  }

  function settleElicitation(message) {
    const entry = waiting.get(message.id)
    if (!entry) return
    clearTimeout(entry.timer)
    waiting.delete(message.id)
    entry.resolve(isObject(message.result) ? message.result : { action: 'cancel' })
  }

  async function handle(message) {
    const { id, method, params } = message
    if (method === undefined) return settleElicitation(message)
    if (id === undefined) return // notification
    switch (method) {
      case 'initialize': {
        clientCapabilities = isObject(params?.capabilities) ? params.capabilities : {}
        const requested = params?.protocolVersion
        return reply(id, {
          protocolVersion: SUPPORTED_VERSIONS.includes(requested) ? requested : SUPPORTED_VERSIONS[0],
          capabilities: { tools: {} },
          serverInfo: { name: 'azoa-devkit', version: '0.1.0' },
        })
      }
      case 'ping':
        return reply(id, {})
      case 'tools/list':
        return reply(id, { tools: toolList })
      case 'tools/call': {
        const { text, isError } = await callTool(params?.name, params?.arguments, context, channel)
        return reply(id, { content: [{ type: 'text', text }], isError })
      }
      default:
        return fail(id, -32601, `Method not found: ${method}`)
    }
  }

  const lines = readline.createInterface({ input })
  const pending = new Set()
  lines.on('line', (line) => {
    if (!line.trim()) return
    let message
    try { message = JSON.parse(line) } catch { return fail(null, -32700, 'Parse error') }
    if (!isObject(message)) return fail(null, -32600, 'Invalid Request')
    const work = handle(message).catch(() => fail(message.id ?? null, -32603, 'Internal error')).finally(() => pending.delete(work))
    pending.add(work)
  })
  return new Promise((resolve) => lines.on('close', () => Promise.all(pending).then(resolve)))
}
