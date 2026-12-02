import assert from 'node:assert/strict'
import { spawn } from 'node:child_process'
import { fileURLToPath } from 'node:url'
import { test } from 'node:test'
import { Client } from '@modelcontextprotocol/sdk/client/index.js'
import { StdioClientTransport } from '@modelcontextprotocol/sdk/client/stdio.js'
import { ElicitRequestSchema } from '@modelcontextprotocol/sdk/types.js'
import { ENVELOPE, FAILURE, newKey, startFakeAzoa, testContext, UUID_A, UUID_B } from './support.mjs'

const serverEntry = fileURLToPath(new URL('../../plugin/server/index.mjs', import.meta.url))

/** The real server process, signed in against a fake API, driven by the official SDK client. */
async function withServer(routes, { elicit } = {}, body) {
  const key = newKey()
  const fake = await startFakeAzoa(routes)
  const { context, dir, cleanup } = testContext()
  context.store.saveSession({ apiUrl: fake.url, key })
  const client = new Client({ name: 'devkit-test', version: '0' }, { capabilities: elicit ? { elicitation: {} } : {} })
  const asked = []
  if (elicit) {
    client.setRequestHandler(ElicitRequestSchema, async (request) => {
      asked.push(request.params.message)
      return elicit
    })
  }
  const transport = new StdioClientTransport({ command: process.execPath, args: [serverEntry], env: { AZOA_DEVKIT_HOME: dir }, stderr: 'pipe' })
  try {
    await client.connect(transport)
    await body({ client, fake, key, asked })
  } finally {
    await client.close()
    await fake.close()
    cleanup()
  }
}

const workflowRoutes = (onStart) => ({
  [`GET /api/action/${UUID_A}`]: () => ({ status: 200, json: ENVELOPE({ name: 'Rota payouts', description: 'Pays the rota.' }) }),
  [`GET /api/action/${UUID_A}/preview`]: () => ({ status: 200, json: ENVELOPE({ publishedVersionHash: 'hash-v1', entries: [{ nodeName: 'Pay' }] }) }),
  [`POST /api/action/${UUID_A}/start-workflow`]: onStart,
})
const startsOf = (fake) => fake.requests.filter((request) => request.path.endsWith('/start-workflow'))
const run = (client, extra = {}) => client.callTool({ name: 'run_workflow', arguments: { actionId: UUID_A, previewHash: 'hash-v1', ...extra } })
const text = (result) => result.content[0].text

test('the real server process speaks MCP to the official client and never lets a key out', async () => {
  await withServer({
    'GET /api/devkit/whoami': () => ({ status: 200, json: ENVELOPE({ displayName: 'Rana Example', scopes: ['dapp:develop'], isTestEnvironment: true }) }),
    [`GET /api/action/runs/${UUID_B}`]: (request) => ({ status: 500, json: FAILURE(`upstream rejected key ${request.headers['x-api-key']}`) }),
  }, {}, async ({ client, fake, key }) => {
    assert.equal((await client.listTools()).tools.length, 9)

    const who = await client.callTool({ name: 'whoami', arguments: {} })
    assert.match(text(who), /Rana Example/)
    assert.match(text(who), /untrusted_server_text/)

    const failed = await client.callTool({ name: 'read_run', arguments: { runId: UUID_B } })
    assert.equal(failed.isError, true)
    assert.ok(!text(failed).includes(key), 'the echoed key is redacted')
    assert.match(text(failed), /\[redacted\]/)
    assert.ok(fake.requests.some((request) => request.headers['x-api-key'] === key), 'the server did use the key it read from the store')
  })
})

test('a client that can elicit: the member is asked, accept starts the run, and the assistant flag is ignored', async () => {
  await withServer(workflowRoutes(() => ({ status: 200, json: ENVELOPE({ id: UUID_B }) })), { elicit: { action: 'accept', content: { confirm: true } } }, async ({ client, fake, asked }) => {
    await client.callTool({ name: 'preview_workflow', arguments: { actionId: UUID_A } })
    const started = await run(client)

    assert.ok(!started.isError, text(started))
    assert.equal(JSON.parse(text(started)).confirmationNote, undefined)
    assert.equal(asked.length, 1)
    assert.match(asked[0], /not from the assistant.*Rota payouts/)
    assert.equal(startsOf(fake)[0].query.get('acknowledgeEconomicEffects'), 'true')
  })
})

test('a client that can elicit: a decline starts nothing even if the assistant says agreed:true', async () => {
  await withServer(workflowRoutes(() => ({ status: 200, json: ENVELOPE({ id: UUID_B }) })), { elicit: { action: 'decline' } }, async ({ client, fake }) => {
    await client.callTool({ name: 'preview_workflow', arguments: { actionId: UUID_A } })
    const refused = await run(client, { agreed: true })

    assert.equal(refused.isError, true)
    assert.match(text(refused), /declined/)
    assert.equal(startsOf(fake).length, 0)
  })
})

test('a client that cannot elicit: agreed:true is required and the result says who confirmed', async () => {
  await withServer(workflowRoutes(() => ({ status: 200, json: ENVELOPE({ id: UUID_B }) })), {}, async ({ client, fake }) => {
    await client.callTool({ name: 'preview_workflow', arguments: { actionId: UUID_A } })
    assert.match(text(await run(client)), /has not agreed/)
    assert.equal(startsOf(fake).length, 0)

    const started = await run(client, { agreed: true })
    assert.ok(!started.isError, text(started))
    assert.match(JSON.parse(text(started)).confirmationNote, /not from the member/)
    assert.equal(startsOf(fake)[0].query.get('acknowledgeEconomicEffects'), 'true')
  })
})

test('a null or malformed line on stdin does not kill the server', async () => {
  const { dir, cleanup } = testContext()
  const child = spawn(process.execPath, [serverEntry], { env: { ...process.env, AZOA_DEVKIT_HOME: dir }, stdio: ['pipe', 'pipe', 'ignore'] })
  const replies = []
  child.stdout.setEncoding('utf8')
  const answered = new Promise((resolve) => {
    child.stdout.on('data', (chunk) => {
      replies.push(...chunk.split('\n').filter(Boolean).map((line) => JSON.parse(line)))
      if (replies.some((reply) => reply.id === 7)) resolve()
    })
  })
  try {
    child.stdin.write('null\n[]\n"text"\n{broken\n')
    child.stdin.write(`${JSON.stringify({ jsonrpc: '2.0', id: 7, method: 'ping' })}\n`)
    await answered

    assert.deepEqual(replies.find((reply) => reply.id === 7).result, {}, 'still answering after the bad lines')
    assert.ok(replies.some((reply) => reply.error?.code === -32600) && replies.some((reply) => reply.error?.code === -32700))
  } finally {
    child.kill()
    cleanup()
  }
})
