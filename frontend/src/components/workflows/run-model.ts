import { formatAmount, type WorkflowTemplate } from './template-model'

export type StepState = 'Pending' | 'Running' | 'Succeeded' | 'Failed' | 'Skipped'

export interface ExecutionRow {
  nodeId: string
  state: StepState
  output?: string
  error?: string
  endedAt?: string
}

export interface ExecutionSnapshot {
  status: string
  nodeExecutions: ExecutionRow[]
}

export interface StepView {
  nodeId: string
  name: string
  label: string
  state: StepState
  /** What the step is waiting for, while it is the one the run is parked on. */
  waitsFor?: string
  error?: string
}

export interface RunEvent {
  stepName: string
  text: string
  from?: string
  to?: string
  amount?: string
  /** Outstanding balance after this step, for ledger steps. */
  outstanding?: string
}

export interface RunFailure {
  stepLabel: string
  reason: string
  recovery: string
  recovered: boolean
}

export type RunControl =
  | { kind: 'continue'; fromNodeId: string; label: string }
  | { kind: 'signal'; gateId: string; label: string }
  | { kind: 'timer' }

export interface RunView {
  steps: StepView[]
  events: RunEvent[]
  failures: RunFailure[]
  control?: RunControl
}

const PLAIN_STATUS: Record<string, { word: string; hint: string }> = {
  Pending: { word: 'Starting', hint: 'The run is queued.' },
  Running: { word: 'Running', hint: 'Steps are running now.' },
  Succeeded: { word: 'Finished', hint: 'Every step that needed to run has run.' },
  Failed: { word: 'Stopped', hint: 'A step failed and nothing recovered it.' },
  Cancelled: { word: 'Cancelled', hint: 'The run was cancelled.' },
  Forked: { word: 'Forked', hint: 'A copy of this run continued elsewhere.' },
  Suspended: { word: 'Waiting for you', hint: 'Press Continue to run the next step.' },
  AwaitingSignal: { word: 'Waiting for a signal', hint: 'The run resumes when the signal is sent.' },
  AwaitingTimer: { word: 'Waiting for time', hint: 'The run resumes by itself.' },
  AwaitingReconciliation: { word: 'Checking settlement', hint: 'The run is confirming an earlier step.' },
}

export function plainStatus(status: string): { word: string; hint: string } {
  return PLAIN_STATUS[status] ?? { word: status, hint: '' }
}

export function isFinished(status: string): boolean {
  return ['Succeeded', 'Failed', 'Cancelled', 'Forked'].includes(status)
}

function readOutput(output?: string): Record<string, unknown> | null {
  if (!output) return null
  try {
    const parsed: unknown = JSON.parse(output)
    return parsed && typeof parsed === 'object' ? (parsed as Record<string, unknown>) : null
  } catch {
    return null
  }
}

function plainReason(nodeType: string, error: string | undefined): string {
  if (!error) return 'The step failed without a message.'
  if (nodeType === 'GateCheck' && error.startsWith('gate not met')) return 'The check was not met.'
  return error
}

/** Joins a run's per-step rows with the template's plain-word guide. */
export function buildRunView(template: WorkflowTemplate, snapshot: ExecutionSnapshot): RunView {
  const rowByNode = new Map(snapshot.nodeExecutions.map((row) => [row.nodeId, row]))
  const steps: StepView[] = template.nodes.map((node) => {
    const row = rowByNode.get(node.id)
    const guide = template.steps[node.name]
    return {
      nodeId: node.id,
      name: node.name,
      label: guide?.label ?? node.name,
      state: row?.state ?? 'Pending',
      error: row?.error,
    }
  })

  const events: RunEvent[] = []
  for (const node of template.nodes) {
    const row = rowByNode.get(node.id)
    const event = template.steps[node.name]?.event
    if (row?.state !== 'Succeeded') continue
    const output = readOutput(row.output)
    const outstanding = typeof output?.outstanding === 'string' ? formatAmount(output.outstanding, template.currency) : undefined
    // A step with no written event that still reports a balance (the balance check) is recorded as its own line.
    if (!event) {
      if (outstanding) events.push({ stepName: node.name, text: template.steps[node.name]?.label ?? node.name, outstanding })
      continue
    }
    events.push({
      stepName: node.name,
      text: event.text,
      from: event.from,
      to: event.to,
      amount: event.amount ? formatAmount(event.amount, template.currency) : undefined,
      outstanding,
    })
  }

  const failures: RunFailure[] = []
  for (const node of template.nodes) {
    const row = rowByNode.get(node.id)
    if (row?.state !== 'Failed') continue
    const arm = template.edges.find((edge) => edge.sourceNodeId === node.id && edge.edgeType === 'OnFailure')
    const armNode = arm ? template.nodes.find((candidate) => candidate.id === arm.targetNodeId) : undefined
    const armDone = armNode ? rowByNode.get(armNode.id)?.state === 'Succeeded' : false
    const armLabel = armNode ? template.steps[armNode.name]?.label ?? armNode.name : ''
    failures.push({
      stepLabel: template.steps[node.name]?.label ?? node.name,
      reason: plainReason(node.nodeType, row.error),
      recovered: armDone,
      recovery: !armNode
        ? 'No recovery step is set for this step, so the run stopped. Start the template again to retry.'
        : armDone ? `Recovery step "${armLabel}" ran, so the run could still finish.` : `Recovery step "${armLabel}" has not finished.`,
    })
  }

  return { steps, events, failures, control: controlFor(template, snapshot, rowByNode) }
}

function controlFor(template: WorkflowTemplate, snapshot: ExecutionSnapshot, rowByNode: Map<string, ExecutionRow>): RunControl | undefined {
  if (snapshot.status === 'AwaitingTimer') return { kind: 'timer' }
  if (snapshot.status === 'AwaitingSignal') {
    const waiting = template.nodes.find((node) => template.steps[node.name]?.wait === 'gated' && rowByNode.get(node.id)?.state !== 'Succeeded')
    const guide = waiting ? template.steps[waiting.name] : undefined
    return guide?.gateId ? { kind: 'signal', gateId: guide.gateId, label: `Send "${guide.label}" signal` } : undefined
  }
  if (snapshot.status !== 'Suspended') return undefined
  // A manual wait that succeeded and whose next step has not started is the one holding the run.
  for (const node of template.nodes) {
    const guide = template.steps[node.name]
    if (guide?.wait !== 'manual' || rowByNode.get(node.id)?.state !== 'Succeeded') continue
    const next = template.edges.find((edge) => edge.sourceNodeId === node.id && edge.edgeType === 'Control')
    const nextState = next ? rowByNode.get(next.targetNodeId)?.state : undefined
    if (!nextState || nextState === 'Pending') return { kind: 'continue', fromNodeId: node.id, label: guide.label }
  }
  return undefined
}

// ─── "Your runs": the runs this browser started, newest first ───

export interface StoredRun {
  runId: string
  templateId: string
  name: string
  startedAt: string
}

const indexKey = (userId: string) => `azoa.workflowRuns.v1.${userId}`
const MAX_STORED_RUNS = 30

export function readStoredRuns(userId: string): StoredRun[] {
  try {
    const raw = window.localStorage.getItem(indexKey(userId))
    const parsed: unknown = raw ? JSON.parse(raw) : []
    return Array.isArray(parsed) ? (parsed as StoredRun[]) : []
  } catch {
    return []
  }
}

export function rememberRun(userId: string, run: StoredRun): void {
  try {
    const rest = readStoredRuns(userId).filter((item) => item.runId !== run.runId)
    window.localStorage.setItem(indexKey(userId), JSON.stringify([run, ...rest].slice(0, MAX_STORED_RUNS)))
  } catch {
    // Storage can be unavailable; the run itself is unaffected.
  }
}
