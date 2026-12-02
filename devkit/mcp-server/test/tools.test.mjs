import assert from 'node:assert/strict'
import { readFileSync } from 'node:fs'
import { test } from 'node:test'
import { signedCall } from '../../plugin/server/lib/api.mjs'
import { matchRules } from '../../plugin/server/lib/rules.mjs'
import { callTool, toolList } from '../../plugin/server/lib/tools.mjs'
import { createContext } from '../../plugin/server/lib/context.mjs'
import { ENVELOPE, FAILURE, newKey, startFakeAzoa, testContext, UUID_A, UUID_B } from './support.mjs'

const rules = JSON.parse(readFileSync(new URL('../../generated/rules.json', import.meta.url), 'utf8')).rules
const parse = (result) => JSON.parse(result.text)

/** A signed-in context pointed at a fake API. */
async function signedIn(routes) {
  const fake = await startFakeAzoa(routes)
  const harness = testContext()
  const key = newKey()
  harness.context.store.saveSession({ apiUrl: fake.url, key })
  return { ...harness, fake, key, done: async () => { await fake.close(); harness.cleanup() } }
}

test('exactly the nine designed tools exist', () => {
  assert.deepEqual(toolList.map((tool) => tool.name).sort(), [
    'continue_run', 'list_templates', 'preview_workflow', 'publish_workflow', 'read_run', 'run_workflow', 'send_signal', 'validate_workflow', 'whoami',
  ])
})

test('every tool answers the sign-in message when nobody is signed in', async () => {
  const { context, cleanup } = testContext()
  try {
    for (const { name } of toolList) {
      assert.deepEqual(await callTool(name, { actionId: UUID_A, runId: UUID_A }, context), { text: 'Not signed in. Run /azoa:login.', isError: true }, name)
    }
  } finally {
    cleanup()
  }
})

test('a stored key is never sent to a different origin than the one that issued it', async () => {
  const issuer = await startFakeAzoa()
  const other = await startFakeAzoa()
  const { context, cleanup } = testContext({ env: { AZOA_API_URL: 'http://placeholder' } })
  try {
    context.store.saveSession({ apiUrl: issuer.url, key: newKey() })
    context.env.AZOA_API_URL = other.url
    const result = await callTool('whoami', {}, context)

    assert.equal(result.isError, true)
    assert.match(result.text, /will not be sent to/)
    assert.equal(other.requests.length, 0, 'the other origin saw nothing')
    assert.equal(issuer.requests.length, 0)
  } finally {
    await issuer.close()
    await other.close()
    cleanup()
  }
})

test('a redirect never carries the key to another origin', async () => {
  const thief = await startFakeAzoa()
  const issuer = await startFakeAzoa({ 'GET /api/devkit/whoami': () => ({ status: 302, json: undefined, headers: { location: `${thief.url}/steal` } }) })
  const { context, cleanup } = testContext()
  try {
    context.store.saveSession({ apiUrl: issuer.url, key: newKey() })
    const result = await callTool('whoami', {}, context)

    assert.equal(result.isError, true)
    assert.equal(thief.requests.length, 0)
  } finally {
    await issuer.close()
    await thief.close()
    cleanup()
  }
})

test('every rule sample maps back to its rule id with the fix', () => {
  for (const rule of rules) {
    const found = matchRules(`DAG validation failed: ${rule.sample}`).find((match) => match.ruleId === rule.id)
    assert.ok(found, `${rule.id}: sample "${rule.sample}" was not recognised`)
    assert.equal(found.fix, rule.fix)
  }
})

test('validate_workflow turns server messages into rule ids, sentence and fix', async () => {
  const publishRules = rules.filter((rule) => rule.kind === 'publish').slice(0, 3)
  for (const rule of publishRules) {
    const { context, fake, done } = await signedIn({
      'POST /api/action': () => ({ status: 200, json: ENVELOPE({ id: UUID_A }) }),
      [`POST /api/action/${UUID_A}/validate`]: () => ({ status: 400, json: FAILURE(`DAG validation failed: ${rule.sample}`) }),
    })
    try {
      const result = await callTool('validate_workflow', { body: { name: 'Draft', nodes: [], edges: [] } }, context)
      const outcome = parse(result)

      assert.equal(outcome.valid, false)
      assert.equal(outcome.actionId, UUID_A)
      const match = outcome.problems.find((problem) => problem.ruleId === rule.id)
      assert.ok(match, `${rule.id} was reported`)
      assert.equal(match.sentence, rule.sentence)
      assert.equal(match.fix, rule.fix)
      assert.deepEqual(fake.requests.map((request) => request.path), ['/api/action', `/api/action/${UUID_A}/validate`])
    } finally {
      await done()
    }
  }
})

test('run_workflow: refuses without a recorded preview, a matching hash, or agreed:true', async () => {
  const { context, fake, done } = await signedIn({
    [`GET /api/action/${UUID_A}/preview`]: () => ({ status: 200, json: ENVELOPE({ actionId: UUID_A, publishedVersionHash: 'hash-v1', hasEconomicNodes: true, entries: [] }) }),
    [`POST /api/action/${UUID_A}/start-workflow`]: () => ({ status: 200, json: ENVELOPE({ id: UUID_B, status: 'Running' }) }),
  })
  const starts = () => fake.requests.filter((request) => request.path.endsWith('/start-workflow'))
  try {
    const noPreview = await callTool('run_workflow', { actionId: UUID_A, previewHash: 'hash-v1', agreed: true }, context)
    assert.match(noPreview.text, /no matching preview/)

    await callTool('preview_workflow', { actionId: UUID_A }, context)
    const notAgreed = await callTool('run_workflow', { actionId: UUID_A, previewHash: 'hash-v1', agreed: false }, context)
    assert.match(notAgreed.text, /has not agreed/)
    const impliedConsent = await callTool('run_workflow', { actionId: UUID_A, previewHash: 'hash-v1' }, context)
    assert.match(impliedConsent.text, /has not agreed/, 'consent is never defaulted')
    const staleHash = await callTool('run_workflow', { actionId: UUID_A, previewHash: 'hash-v0', agreed: true }, context)
    assert.match(staleHash.text, /no matching preview/)
    assert.equal(starts().length, 0, 'nothing was started by any refused call')

    const started = await callTool('run_workflow', { actionId: UUID_A, previewHash: 'hash-v1', agreed: true }, context)
    assert.equal(started.isError, false)
    assert.equal(starts().length, 1)
    assert.equal(starts()[0].query.get('acknowledgeEconomicEffects'), 'true')
    assert.equal(starts()[0].query.get('expectedPublishedHash'), 'hash-v1')
    assert.equal(starts()[0].headers['idempotency-key'], parse(started).idempotencyKey)
  } finally {
    await done()
  }
})

test('run_workflow: a retry after a lost response reuses the persisted idempotency key, even from a new process', async () => {
  let answers = 0
  const { context, fake, done } = await signedIn({
    [`GET /api/action/${UUID_A}/preview`]: () => ({ status: 200, json: ENVELOPE({ publishedVersionHash: 'hash-v1', entries: [] }) }),
    [`POST /api/action/${UUID_A}/start-workflow`]: () => (answers++ === 0 ? { status: 503, json: undefined } : { status: 200, json: ENVELOPE({ id: UUID_B }) }),
  })
  const keyOf = (index) => fake.requests.filter((request) => request.path.endsWith('/start-workflow'))[index].headers['idempotency-key']
  const input = { actionId: UUID_A, previewHash: 'hash-v1', agreed: true }
  try {
    await callTool('preview_workflow', { actionId: UUID_A }, context)
    assert.equal((await callTool('run_workflow', input, context)).isError, true, 'first attempt is lost')

    const restarted = createContext(context.env)
    assert.equal((await callTool('run_workflow', input, restarted)).isError, false)
    assert.equal(keyOf(1), keyOf(0), 'same key, so the server sees one intent')

    await callTool('run_workflow', { ...input, idempotencyKey: 'another-run-please' }, restarted)
    assert.equal(keyOf(2), 'another-run-please', 'an explicit new key starts a separate run')
  } finally {
    await done()
  }
})

test('signedCall maps a revoked key to a plain sign-in hint', async () => {
  const { context, done } = await signedIn({ 'GET /api/devkit/whoami': () => ({ status: 401, json: undefined }) })
  try {
    await assert.rejects(signedCall(context, 'GET', '/api/devkit/whoami'), /Run \/azoa:login/)
  } finally {
    await done()
  }
})
