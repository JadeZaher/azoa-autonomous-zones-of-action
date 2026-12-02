// Run: node --test scripts/build-devkit/
import assert from 'node:assert/strict'
import fs from 'node:fs'
import os from 'node:os'
import path from 'node:path'
import { test } from 'node:test'
import { fileURLToPath } from 'node:url'
import { buildOutputs, injectMarkers } from './lib.mjs'

const repoRoot = path.resolve(path.dirname(fileURLToPath(import.meta.url)), '../..')
const readRepo = (relative) => fs.readFileSync(path.join(repoRoot, relative), 'utf8').replace(/\r\n/g, '\n')

const rule = (id, kind = 'publish') => ({ kind, id, title: `Title ${id}`, sentence: `Sentence ${id}.`, pattern: `^${id}`, sample: id, source: 'x.cs', fragment: id })
const template = (id, rules) => ({
  id, name: `Name ${id}`, outcome: 'Outcome.', complexity: 'starter', situation: 'Situation.',
  financialEvents: ['Event'], adapt: ['Adapt'], rules, limits: null,
  steps: [{ name: 'A', label: 'Step A', nodeType: 'LoanOpen', does: '', reads: '', makes: '', waitsFor: null, isEntry: true, isTerminal: true }],
  edges: [],
  createPayload: { name: `Name ${id}`, description: 'Outcome.', nodes: [{ name: 'A', nodeType: 'LoanOpen', config: '{"principal":"100"}', isEntry: true, isTerminal: true }], edges: [], isPublic: false },
})

/** A throwaway repo root holding only the generator's inputs. */
function fixture({ rules, templates, skill = '', fixes = {}, prompts = {} }) {
  const root = fs.mkdtempSync(path.join(os.tmpdir(), 'devkit-'))
  const put = (relative, content) => {
    fs.mkdirSync(path.dirname(path.join(root, relative)), { recursive: true })
    fs.writeFileSync(path.join(root, relative), content)
  }
  put('frontend/src/components/action-builder/workflow-rules.json', JSON.stringify({ note: 'n', rules }))
  put('devkit/generated/templates.json', JSON.stringify({ templates }))
  put('devkit/rule-fixes.json', JSON.stringify(fixes))
  if (skill) put('devkit/plugin/skills/azoa-demo/SKILL.md', skill)
  for (const [file, text] of Object.entries(prompts)) put(`devkit/plugin/prompts/${file}.md`, text)
  return root
}

test('rule and template counts in every output match the sources', () => {
  const root = fixture({ rules: [rule('one'), rule('two', 'run'), rule('three')], templates: [template('t1', ['one']), template('t2', ['two'])], prompts: { '01-a': '# A\n\nDo a.' } })
  const out = buildOutputs(root)

  assert.equal(JSON.parse(out.get('devkit/generated/rules.json')).rules.length, 3)
  assert.equal(JSON.parse(out.get('frontend/src/app/developers/_generated/rules.json')).rules.length, 3)
  assert.equal(JSON.parse(out.get('frontend/src/app/developers/_generated/templates.json')).templates.length, 2)
  assert.deepEqual(JSON.parse(out.get('frontend/src/app/developers/_generated/prompts.json')).prompts, [{ id: '01-a', title: 'A', text: 'Do a.' }])
  const rulesMarkdown = out.get('devkit/plugin/skills/azoa-rules-and-validator/references/rules.md')
  assert.match(rulesMarkdown, /3 rules: 2 are checked when you publish, 1 govern/)
  assert.equal(rulesMarkdown.match(/^### `/gm).length, 3)
  assert.equal(out.get('devkit/plugin/skills/azoa-template-walkthroughs/references/templates.md').match(/^## Name /gm).length, 2)
})

test('a rule added to workflow-rules.json appears in every output, with its fix and the templates that teach it', () => {
  const rules = [rule('one')]
  const templates = [template('t1', ['one'])]
  const before = buildOutputs(fixture({ rules, templates }))
  const after = buildOutputs(fixture({ rules: [...rules, rule('brand-new')], templates: [templates[0], template('t2', ['brand-new'])], fixes: { 'brand-new': 'Do the new thing.' } }))

  assert.equal(before.get('devkit/generated/rules.json').includes('brand-new'), false)
  for (const file of ['devkit/generated/rules.json', 'frontend/src/app/developers/_generated/rules.json', 'devkit/plugin/skills/azoa-rules-and-validator/references/rules.md']) {
    assert.match(after.get(file), /brand-new/, file)
  }
  assert.match(after.get('devkit/plugin/skills/azoa-rules-and-validator/references/rules.md'), /Fix: Do the new thing\./)
  assert.deepEqual(JSON.parse(after.get('devkit/generated/rules.json')).rules[1].taughtBy, ['t2'])
})

test('the builder-only fields (fragment, note) never reach the machine copy', () => {
  const out = buildOutputs(fixture({ rules: [rule('one')], templates: [] }))
  assert.equal(out.get('devkit/generated/rules.json').includes('fragment'), false)
  assert.equal(out.get('devkit/generated/rules.json').includes('"note"'), false)
})

test('a template that cites a rule the rules file does not have fails the build', () => {
  const root = fixture({ rules: [rule('one')], templates: [template('t1', ['ghost'])] })
  assert.throws(() => buildOutputs(root), /unknown rule "ghost"/)
})

test('a skill example marker is rewritten to the catalogue body, and a stale hand edit does not survive', () => {
  const skill = '# Demo\n\n<!-- devkit:payload t1 -->\n```json\n{"hand":"typed"}\n```\n<!-- /devkit:payload -->\n'
  const root = fixture({ rules: [rule('one')], templates: [template('t1', ['one'])], skill })
  const injected = buildOutputs(root).get('devkit/plugin/skills/azoa-demo/SKILL.md')

  const body = injected.match(/```json\n([\s\S]*?)\n```/)[1]
  assert.deepEqual(JSON.parse(body), template('t1', ['one']).createPayload)
  assert.equal(injected.includes('hand'), false)
})

test('a marker naming a template that does not exist fails instead of leaving a stale example', () => {
  assert.throws(() => injectMarkers('<!-- devkit:payload nope -->\n<!-- /devkit:payload -->', { templates: [] }), /unknown template "nope"/)
})

// The real repository: no example workflow in a skill may be hand-typed.
test('every workflow body embedded in a skill is exactly a catalogue template body', () => {
  const { templates } = JSON.parse(readRepo('devkit/generated/templates.json'))
  const skillsDir = path.join(repoRoot, 'devkit/plugin/skills')
  const skillFiles = fs.readdirSync(skillsDir).map((name) => `devkit/plugin/skills/${name}/SKILL.md`)
  assert.equal(skillFiles.length, 8)

  let markedExamples = 0
  for (const file of skillFiles) {
    const text = readRepo(file)
    for (const [, id, body] of text.matchAll(/<!-- devkit:payload ([a-z0-9-]+) -->\n```json\n([\s\S]*?)\n```\n<!-- \/devkit:payload -->/g)) {
      const catalogue = templates.find((candidate) => candidate.id === id)
      assert.ok(catalogue, `${file}: unknown template ${id}`)
      assert.deepEqual(JSON.parse(body), catalogue.createPayload, `${file}: ${id} differs from the catalogue`)
      markedExamples++
    }
    // Any other fenced JSON that looks like a workflow is a hand-typed example.
    const outsideMarkers = text.replace(/<!-- devkit:payload[\s\S]*?<!-- \/devkit:payload -->/g, '')
    for (const [, fence] of outsideMarkers.matchAll(/```json\n([\s\S]*?)\n```/g)) {
      assert.equal(/"nodeType"|"nodes"/.test(fence), false, `${file}: hand-typed workflow JSON; use a devkit:payload marker`)
    }
  }
  assert.ok(markedExamples >= 4, 'the skills should teach with at least four catalogue examples')
})

test('the committed generated files are what the generator produces now', () => {
  for (const [relative, content] of buildOutputs(repoRoot)) {
    assert.equal(readRepo(relative), content, `${relative} is stale: run node scripts/build-devkit.mjs`)
  }
})
