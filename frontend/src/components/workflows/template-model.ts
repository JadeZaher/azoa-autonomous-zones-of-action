export type Complexity = 'Starter' | 'Intermediate' | 'Advanced'
export type Need = 'wallet'

export interface StepEvent {
  text: string
  from?: string
  to?: string
  amount?: string
}

export interface StepGuide {
  label: string
  does: string
  reads: string
  makes: string
  waitsFor?: string
  wait?: 'manual' | 'gated' | 'timer'
  gateId?: string
  event?: StepEvent
}

export interface TemplateNode {
  id: string
  name: string
  nodeType: string
  executionOrder: number
  isEntry: boolean
  isTerminal: boolean
}

export interface TemplateEdge {
  id: string
  sourceNodeId: string
  targetNodeId: string
  edgeType: string
  condition?: string
}

/** A public action as returned by `GET /api/action/public`. */
export interface PublicAction {
  id: string
  name: string
  description?: string
  status: string
  nodes: TemplateNode[]
  edges: TemplateEdge[]
  metadata: Record<string, string>
}

export interface WorkflowTemplate {
  actionId: string
  templateId: string
  name: string
  outcome: string
  complexity: Complexity
  needs: Need[]
  currency: string
  situation: string
  events: string[]
  adapt: string[]
  rules: string[]
  limits?: string
  /** Why this template cannot be run on this node yet; it stays visible but its action is off. */
  unavailable?: string
  steps: Record<string, StepGuide>
  nodes: TemplateNode[]
  edges: TemplateEdge[]
  /** Set on a member-published workflow: it has no seeded guide, only its author. */
  community?: { author: string }
}

const GUIDE_KEY = 'template.guide'

/** The seeder writes enum names in camelCase ("starter"); the UI vocabulary is capitalised. Unknown values sort last as Advanced. */
export function normalizeComplexity(value: unknown): Complexity {
  const lower = typeof value === 'string' ? value.trim().toLowerCase() : ''
  return lower === 'starter' ? 'Starter' : lower === 'intermediate' ? 'Intermediate' : 'Advanced'
}

/** Keeps only seeded templates; a malformed guide hides that template rather than breaking the page. */
export function parseTemplates(actions: PublicAction[]): WorkflowTemplate[] {
  const templates: WorkflowTemplate[] = []
  for (const action of actions) {
    const raw = action.metadata?.[GUIDE_KEY]
    if (!raw || action.status !== 'Active') continue
    try {
      const guide = JSON.parse(raw) as Omit<WorkflowTemplate, 'actionId' | 'templateId' | 'name' | 'nodes' | 'edges'> & { id: string }
      templates.push({
        ...guide,
        complexity: normalizeComplexity(guide.complexity),
        actionId: action.id,
        templateId: guide.id,
        name: action.name,
        needs: guide.needs ?? [],
        nodes: [...action.nodes].sort((a, b) => a.executionOrder - b.executionOrder),
        edges: action.edges,
      })
    } catch {
      continue
    }
  }
  const order: Record<Complexity, number> = { Starter: 0, Intermediate: 1, Advanced: 2 }
  return templates.sort((a, b) => order[a.complexity] - order[b.complexity] || a.name.localeCompare(b.name))
}

const COMMUNITY_LABEL_KEY = 'community.label'
const COMMUNITY_AUTHOR_KEY = 'community.author'

/** Member-published workflows: Active, stamped "Community" by the server at publish, and without a seeded guide. */
export function parseCommunity(actions: PublicAction[]): WorkflowTemplate[] {
  return actions
    .filter((action) => action.status === 'Active' && action.metadata?.[COMMUNITY_LABEL_KEY] === 'Community' && !action.metadata?.[GUIDE_KEY])
    .map((action): WorkflowTemplate => ({
      actionId: action.id,
      templateId: `community-${action.id}`,
      name: action.name,
      outcome: action.description ?? 'A workflow shared by a member.',
      complexity: 'Starter',
      needs: [],
      currency: '',
      situation: action.description ?? '',
      events: [],
      adapt: [],
      rules: [],
      steps: {},
      nodes: [...action.nodes].sort((a, b) => a.executionOrder - b.executionOrder),
      edges: action.edges,
      community: { author: action.metadata?.[COMMUNITY_AUTHOR_KEY] ?? 'A member' },
    }))
    .sort((a, b) => a.name.localeCompare(b.name))
}

/** Amounts are whole minor units (cents) as text; 12000 USD shows as 120.00 USD. */
export function formatAmount(minorUnits: string, currency: string): string {
  if (!/^\d+$/.test(minorUnits)) return `${minorUnits} ${currency}`
  const padded = minorUnits.padStart(3, '0')
  const whole = padded.slice(0, -2).replace(/\B(?=(\d{3})+(?!\d))/g, ',')
  return `${whole}.${padded.slice(-2)} ${currency}`
}

export interface UnmetNeed {
  need: Need
  sentence: string
  fix?: { label: string; href: string }
}

export interface MemberFacts {
  walletCount: number
}

const NEED_CHECKS: Record<Need, (facts: MemberFacts) => UnmetNeed | null> = {
  wallet: (facts) => (facts.walletCount > 0 ? null : {
    need: 'wallet',
    sentence: 'Needs a test wallet, and you have none yet.',
    fix: { label: 'Create a test wallet', href: '/wallets' },
  }),
}

export function unmetNeeds(template: WorkflowTemplate, facts: MemberFacts): UnmetNeed[] {
  return template.needs.map((need) => NEED_CHECKS[need]?.(facts)).filter((item): item is UnmetNeed => item !== null)
}

export function needLabel(need: Need): string {
  return need === 'wallet' ? 'A test wallet' : need
}

/** The step's plain label, falling back to its raw name when the guide has no entry. */
export function stepLabel(template: WorkflowTemplate, stepName: string): string {
  return template.steps[stepName]?.label ?? stepName
}
