import assert from 'node:assert/strict'
import { fileURLToPath } from 'node:url'
import { test } from 'node:test'
import { Client } from '@modelcontextprotocol/sdk/client/index.js'
import { StdioClientTransport } from '@modelcontextprotocol/sdk/client/stdio.js'
import { ENVELOPE, FAILURE, newKey, startFakeAzoa, testContext, UUID_B } from './support.mjs'

const serverEntry = fileURLToPath(new URL('../../plugin/server/index.mjs', import.meta.url))

test('the real server process speaks MCP to the official client and never lets a key out', async () => {
  const key = newKey()
  const fake = await startFakeAzoa({
    'GET /api/devkit/whoami': () => ({ status: 200, json: ENVELOPE({ displayName: 'Rana Example', scopes: ['dapp:develop'], isTestEnvironment: true }) }),
    [`GET /api/action/runs/${UUID_B}`]: (request) => ({ status: 500, json: FAILURE(`upstream rejected key ${request.headers['x-api-key']}`) }),
  })
  const { context, dir, cleanup } = testContext()
  context.store.saveSession({ apiUrl: fake.url, key })
  const client = new Client({ name: 'devkit-test', version: '0' })
  const transport = new StdioClientTransport({ command: process.execPath, args: [serverEntry], env: { AZOA_DEVKIT_HOME: dir }, stderr: 'pipe' })
  try {
    await client.connect(transport)

    const { tools } = await client.listTools()
    assert.equal(tools.length, 9)

    const who = await client.callTool({ name: 'whoami', arguments: {} })
    assert.match(who.content[0].text, /Rana Example/)
    assert.ok(!who.isError)

    const failed = await client.callTool({ name: 'read_run', arguments: { runId: UUID_B } })
    assert.equal(failed.isError, true)
    assert.ok(!failed.content[0].text.includes(key), 'the echoed key is redacted')
    assert.match(failed.content[0].text, /\[redacted\]/)
    assert.ok(fake.requests.some((request) => request.headers['x-api-key'] === key), 'the server did use the key it read from the store')
  } finally {
    await client.close()
    await fake.close()
    cleanup()
  }
})
