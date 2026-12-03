import { describe, expect, it } from 'vitest'
import { buildRunView } from '../run-model'
import { normalizeComplexity, parseTemplates, type PublicAction } from '../template-model'

const action = (id: string, name: string, complexity: string): PublicAction => ({
  id, name, status: 'Active', nodes: [], edges: [],
  metadata: { 'template.guide': JSON.stringify({ id, outcome: 'o', complexity, needs: [], currency: 'USD', situation: 's', events: [], adapt: [], rules: [], limits: '', steps: {} }) },
})

describe('template order', () => {
  it('lists starters first even though the server writes camelCase complexity', () => {
    const parsed = parseTemplates([action('a', 'Alpha advanced', 'advanced'), action('b', 'Beta starter', 'starter'), action('c', 'Gamma intermediate', 'intermediate'), action('d', 'Delta starter', 'starter')])
    expect(parsed.map((template) => template.name)).toEqual(['Beta starter', 'Delta starter', 'Gamma intermediate', 'Alpha advanced'])
    expect(parsed[0].complexity).toBe('Starter')
  })

  it.each([['STARTER', 'Starter'], [' intermediate ', 'Intermediate'], ['whatever', 'Advanced'], [undefined, 'Advanced']])('normalises %s', (raw, expected) => {
    expect(normalizeComplexity(raw)).toBe(expected)
  })
})

describe('what was recorded', () => {
  it('includes the balance step when it reports what is still owed', () => {
    const template = parseTemplates([{
      ...action('t', 'Plan', 'starter'),
      nodes: [{ id: 'n1', name: 'Check_balance', nodeType: 'LoanBalance', executionOrder: 0, isEntry: true, isTerminal: true }],
    }])[0]
    template.steps = { Check_balance: { label: 'Check the balance', does: '', reads: '', makes: '' } }

    const view = buildRunView(template, { status: 'Succeeded', nodeExecutions: [{ nodeId: 'n1', state: 'Succeeded', output: '{"outstanding":"7000"}' }] })

    expect(view.events).toEqual([{ stepName: 'Check_balance', text: 'Check the balance', outstanding: '70.00 USD' }])
  })
})
