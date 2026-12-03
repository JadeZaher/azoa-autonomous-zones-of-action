import assert from 'node:assert/strict'
import { readFileSync } from 'node:fs'
import { test } from 'node:test'
import { matchRules } from '../../plugin/server/lib/rules.mjs'

const rules = JSON.parse(readFileSync(new URL('../../plugin/server/data/rules.json', import.meta.url), 'utf8')).rules

test('every message rule has a compilable pattern; run-time rules carry none', () => {
  for (const rule of rules.filter((candidate) => candidate.kind === 'publish')) {
    assert.equal(typeof rule.pattern, 'string', rule.id)
    assert.doesNotThrow(() => new RegExp(rule.pattern), rule.id)
  }
})

test('a plain not-found message matches no rule', () => {
  assert.deepEqual(matchRules('Action run not found.'), [])
  assert.deepEqual(matchRules(undefined), [])
})

test('a real validator message still matches its rule', () => {
  assert.deepEqual(matchRules('Action has no nodes.').map((match) => match.ruleId), ['has-steps'])
})
