import rulesFile from '../action-builder/workflow-rules.json'

export interface WorkflowRule {
  id: string
  kind: 'publish' | 'run'
  title: string
  sentence: string
  /** Publish rules only: matches the server validator message (named group `steps` captures the step names). */
  pattern?: string
  sample?: string
}

export const WORKFLOW_RULES: readonly WorkflowRule[] = rulesFile.rules as WorkflowRule[]

const RULES_BY_ID = new Map(WORKFLOW_RULES.map((rule) => [rule.id, rule]))

export function ruleById(id: string): WorkflowRule | undefined {
  return RULES_BY_ID.get(id)
}

export interface ExplainedMessage {
  /** The rule's plain sentence, or the server's own wording when no rule matches. */
  sentence: string
  ruleId?: string
  /** Step names the message points at, as the server wrote them. */
  steps: string[]
  /** The server's original wording, kept for people who want the detail. */
  detail: string
}

const COMPILED = WORKFLOW_RULES.filter((rule) => rule.kind === 'publish' && rule.pattern).map((rule) => ({
  rule,
  // The server pattern uses .NET named groups, which JavaScript spells the same way.
  regex: new RegExp(rule.pattern!),
}))

/** Turns one server validation message into the rule sentence it violates, plus the steps it names. */
export function explainValidationMessage(message: string): ExplainedMessage {
  const detail = message.trim()
  for (const { rule, regex } of COMPILED) {
    const match = regex.exec(detail)
    if (!match) continue
    const named = match.groups?.steps
    const quoted = named ? named.split(/,\s*/) : [...detail.matchAll(/'([^']+)'/g)].map((m) => m[1]).slice(0, 2)
    return { sentence: rule.sentence, ruleId: rule.id, steps: quoted, detail }
  }
  return { sentence: detail, steps: [], detail }
}

/** Splits a joined publish failure ("Publish failed — DAG invalid: a; b") into its messages. */
export function splitServerMessages(message: string): string[] {
  const body = message.replace(/^Publish failed — [^:]+: /, '').replace(/^DAG validation failed: /, '')
  return body.includes('; ') ? body.split('; ').map((part) => part.trim()).filter(Boolean) : [body.trim()]
}
