import readline from 'node:readline'
import { scrub } from './scrub.mjs'
import { callTool, toolList } from './tools.mjs'

const SUPPORTED_VERSIONS = ['2025-11-25', '2025-06-18', '2025-03-26', '2024-11-05']

/** Minimal MCP stdio server: newline-delimited JSON-RPC, tools only. See mcp-server/AGENTS.md section protocol. */
export function serve({ input, output, context }) {
  const send = (message) => output.write(`${scrub(JSON.stringify(message))}\n`)
  const reply = (id, result) => send({ jsonrpc: '2.0', id, result })
  const fail = (id, code, message) => send({ jsonrpc: '2.0', id, error: { code, message } })

  async function handle(message) {
    const { id, method, params } = message
    if (id === undefined) return // notification
    switch (method) {
      case 'initialize': {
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
        const { text, isError } = await callTool(params?.name, params?.arguments, context)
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
    const work = handle(message).catch(() => fail(message.id ?? null, -32603, 'Internal error')).finally(() => pending.delete(work))
    pending.add(work)
  })
  return new Promise((resolve) => lines.on('close', () => Promise.all(pending).then(resolve)))
}
