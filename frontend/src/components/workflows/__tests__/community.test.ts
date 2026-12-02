import { describe, expect, it } from 'vitest'
import { parseCommunity, parseTemplates, type PublicAction } from '../template-model'

const node = (id: string, executionOrder: number) => ({
  id, name: `Step ${id}`, nodeType: 'HolonCreate', executionOrder, isEntry: executionOrder === 0, isTerminal: false,
})

const action = (overrides: Partial<PublicAction>): PublicAction => ({
  id: 'a1', name: 'Roster', description: 'Track a roster', status: 'Active', nodes: [node('n2', 1), node('n1', 0)], edges: [], metadata: {}, ...overrides,
})

describe('parseCommunity', () => {
  it('lists only Active workflows the server stamped Community, with the author and ordered steps', () => {
    const community = parseCommunity([
      action({ id: 'mine', metadata: { 'community.label': 'Community', 'community.author': 'Ada' } }),
      action({ id: 'draft', status: 'Draft', metadata: { 'community.label': 'Community' } }),
      action({ id: 'plain', metadata: {} }),
    ])

    expect(community.map((item) => item.actionId)).toEqual(['mine'])
    expect(community[0].community).toEqual({ author: 'Ada' })
    expect(community[0].nodes.map((item) => item.id)).toEqual(['n1', 'n2'])
  })

  it('keeps system templates out of the community list and the other way round', () => {
    const guide = JSON.stringify({ id: 'loan', outcome: 'x', complexity: 'Starter', currency: 'USD', situation: '', events: [], adapt: [], rules: [], steps: {} })
    const system = action({ id: 'sys', metadata: { 'template.guide': guide, 'community.label': 'Community' } })
    const mine = action({ id: 'mine', metadata: { 'community.label': 'Community', 'community.author': 'Ada' } })

    expect(parseCommunity([system, mine]).map((item) => item.actionId)).toEqual(['mine'])
    expect(parseTemplates([system, mine]).map((item) => item.actionId)).toEqual(['sys'])
  })
})
