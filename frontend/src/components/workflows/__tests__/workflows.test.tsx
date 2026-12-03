import { cleanup, render, screen, waitFor, within } from '@testing-library/react'
import userEvent from '@testing-library/user-event'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { WorkflowsHome } from '../workflows-home'
import { RulesPanel } from '../rules-panel'
import { DagWarningList } from '../../action-builder/panels/dag-warning-list'
import { WORKFLOW_RULES, explainValidationMessage } from '../rules'
import type { PublicAction } from '../template-model'

const mocks = vi.hoisted(() => ({
  listPublicActions: vi.fn(),
  request: vi.fn(),
  previewRun: vi.fn(),
  startWorkflow: vi.fn(),
  getExecutionState: vi.fn(),
  getRunStatus: vi.fn(),
  advance: vi.fn(),
  signal: vi.fn(),
}))

vi.mock('@/lib/azoa', () => ({
  azoa: {
    api: { listPublicActions: mocks.listPublicActions, request: mocks.request },
    workflow: {
      previewRun: mocks.previewRun, startWorkflow: mocks.startWorkflow, getExecutionState: mocks.getExecutionState,
      getRunStatus: mocks.getRunStatus, advance: mocks.advance, signal: mocks.signal,
    },
  },
  isOk: (result: { ok: boolean }) => result.ok,
}))

// The canvas needs real layout; the step list beside it carries the same information.
vi.mock('@/components/action-builder/dag-flow', () => ({ DagFlow: () => <div data-testid="graph" /> }))

const ok = <T,>(value: T) => ({ ok: true as const, value })

function templateAction(id: string, name: string, complexity: string, needs: string[] = []): PublicAction {
  const nodes = ['Open', 'Pay', 'Check'].map((step, index) => ({
    id: `${id}-${step}`, name: step, nodeType: 'LoanOpen', executionOrder: index, isEntry: index === 0, isTerminal: index === 2,
  }))
  const guide = {
    id, outcome: `${name} outcome`, complexity, needs, currency: 'USD', situation: 'A freelancer invoices a client.',
    events: ['Invoice opened'], adapt: ['Change the amount.'], rules: ['no-cycles'], limits: 'Records only.',
    steps: {
      Open: { label: 'Open the invoice', does: 'Creates the ledger.', reads: 'Nothing.', makes: 'A ledger.', event: { text: 'Opened ledger', to: 'Client', amount: '12000' } },
      Pay: { label: 'Record the payment', does: 'Adds a payment.', reads: 'Ledger.', makes: 'Ledger.', event: { text: 'Payment recorded', from: 'Client', to: 'Freelancer', amount: '5000' } },
      Check: { label: 'Check the balance', does: 'Reads it.', reads: 'Ledger.', makes: 'Balance.' },
    },
  }
  return {
    id: `action-${id}`, name, status: 'Active', nodes,
    edges: [
      { id: 'e1', sourceNodeId: `${id}-Open`, targetNodeId: `${id}-Pay`, edgeType: 'Control' },
      { id: 'e2', sourceNodeId: `${id}-Pay`, targetNodeId: `${id}-Check`, edgeType: 'Control' },
    ],
    metadata: { 'template.id': id, 'template.guide': JSON.stringify(guide) },
  }
}

const STARTER = templateAction('starter', 'Invoice and part payment', 'Starter')
const WALLET_ONE = templateAction('needs-wallet', 'Receipt for a payment', 'Intermediate', ['wallet'])

function finishedState(runStatus = 'Succeeded') {
  return {
    runId: 'run-1', actionId: 'action-starter', status: runStatus,
    nodeExecutions: [
      { nodeId: 'starter-Open', state: 'Succeeded', output: '{"outstanding":"12000"}' },
      { nodeId: 'starter-Pay', state: 'Succeeded', output: '{"outstanding":"7000"}' },
      { nodeId: 'starter-Check', state: 'Succeeded', output: '{"outstanding":"7000"}' },
    ],
  }
}

function renderHome(wallets: unknown[] = [{}]) {
  mocks.listPublicActions.mockResolvedValue(ok([STARTER, WALLET_ONE]))
  mocks.request.mockImplementation(async (_method: string, path: string) => (path === '/api/wallet' ? ok(wallets) : ok([])))
  const onScratch = vi.fn()
  render(<WorkflowsHome userId="member-1" onStartFromScratch={onScratch} />)
  return { onScratch }
}

describe('workflow templates', () => {
  beforeEach(() => {
    window.localStorage.clear()
    Object.values(mocks).forEach((mock) => mock.mockReset())
    mocks.previewRun.mockResolvedValue(ok({ actionId: 'action-starter', publishedVersionHash: 'hash-1', hasEconomicNodes: false, entries: [] }))
    mocks.startWorkflow.mockResolvedValue(ok({ id: 'run-1', actionId: 'action-starter', status: 'Running', startedAt: '2026-12-01T10:00:00Z' }))
    mocks.getExecutionState.mockResolvedValue(ok(finishedState()))
    mocks.getRunStatus.mockResolvedValue(ok({ id: 'run-1', status: 'Succeeded' }))
  })
  afterEach(cleanup)

  it('opens on a gallery showing complexity, steps and needs, and offers a blank start', async () => {
    const { onScratch } = renderHome()
    const card = await screen.findByRole('article', { name: 'Invoice and part payment' })
    expect(within(card).getByText('Starter')).toBeInTheDocument()
    expect(within(card).getByText(/3 steps/)).toBeInTheDocument()
    expect(within(card).getByText(/Invoice and part payment outcome/)).toBeInTheDocument()
    expect(within(card).getByRole('button', { name: 'Use template Invoice and part payment' })).toBeEnabled()

    await userEvent.click(screen.getByRole('button', { name: 'Start from scratch' }))
    expect(onScratch).toHaveBeenCalled()
  })

  it('keeps a template that needs a wallet visible, says what is missing and links the fix', async () => {
    renderHome([])
    const card = await screen.findByRole('article', { name: 'Receipt for a payment' })
    expect(within(card).getByText(/Needs a test wallet, and you have none yet/)).toBeInTheDocument()
    expect(within(card).getByRole('link', { name: 'Create a test wallet' })).toHaveAttribute('href', '/wallets')
    expect(within(card).getByRole('button', { name: /Use template/ })).toBeDisabled()
  })

  it('keeps a template this node cannot run visible, with the reason and no run button', async () => {
    const blocked = templateAction('blocked', 'Payroll batch', 'Advanced')
    const guide = JSON.parse(blocked.metadata['template.guide'])
    guide.unavailable = 'Does not finish on this node yet.'
    blocked.metadata['template.guide'] = JSON.stringify(guide)
    mocks.listPublicActions.mockResolvedValue(ok([blocked]))
    mocks.request.mockResolvedValue(ok([{}]))
    render(<WorkflowsHome userId="member-1" onStartFromScratch={vi.fn()} />)
    const card = await screen.findByRole('article', { name: 'Payroll batch' })
    expect(within(card).getByText('Does not finish on this node yet.')).toBeInTheDocument()
    expect(within(card).getByRole('button', { name: /Use template/ })).toBeDisabled()
  })

  it('walks open, review, run, result, then reopens the finished run from Your runs', async () => {
    const user = userEvent.setup()
    renderHome()
    await user.click(await screen.findByRole('button', { name: 'Use template Invoice and part payment' }))

    const how = screen.getByRole('region', { name: 'How this works' })
    expect(within(how).getByText('A freelancer invoices a client.')).toBeInTheDocument()
    const steps = screen.getByRole('region', { name: 'Steps' })
    expect(within(steps).getByText('Open the invoice')).toBeInTheDocument()

    const run = await screen.findByRole('button', { name: 'Run this template' })
    await waitFor(() => expect(run).toBeEnabled())
    expect(screen.getByText(/It moves no value/)).toBeInTheDocument()
    await user.click(run)

    expect(mocks.startWorkflow).toHaveBeenCalledWith('action-starter', expect.objectContaining({ acknowledgeEconomicEffects: false, expectedPublishedHash: 'hash-1' }))
    const result = await screen.findByRole('region', { name: 'Run result' })
    expect(await within(result).findByText('Finished')).toBeInTheDocument()
    expect(within(result).getByText('50.00 USD')).toBeInTheDocument()
    // The payment step and the balance check both report what is still owed.
    expect(within(result).getAllByText('Still owed: 70.00 USD')).toHaveLength(2)
    expect(within(result).getByText('Check the balance')).toBeInTheDocument()

    await user.click(screen.getByRole('button', { name: 'All templates' }))
    const runs = await screen.findByRole('region', { name: 'Your runs' })
    await user.click(await within(runs).findByRole('button', { name: /Invoice and part payment/ }))
    expect(await screen.findByRole('region', { name: 'Run result' })).toBeInTheDocument()
    expect(mocks.getExecutionState).toHaveBeenCalledWith('run-1')
  })

  it('makes the member agree before value moves', async () => {
    const user = userEvent.setup()
    mocks.previewRun.mockResolvedValue(ok({ actionId: 'action-starter', publishedVersionHash: 'hash-1', hasEconomicNodes: true, entries: [{ nodeId: 'n', nodeName: 'Pay', nodeType: 'Grant', amount: '5' }] }))
    renderHome()
    await user.click(await screen.findByRole('button', { name: 'Use template Invoice and part payment' }))
    const run = await screen.findByRole('button', { name: 'Run this template' })
    await screen.findByText(/Pay: 5/)
    expect(run).toBeDisabled()
    await user.click(screen.getByRole('checkbox', { name: /I agree to the value movements/ }))
    expect(run).toBeEnabled()
  })

  it('asks for agreement before the workflow changes the runner account, and reviews again when the author republished', async () => {
    const user = userEvent.setup()
    const preview = (hash: string, summary: string) => ok({
      actionId: 'action-starter', publishedVersionHash: hash, hasEconomicNodes: false, entries: [],
      hasAccountEffects: true, accountEffectsSummary: summary,
    })
    mocks.previewRun.mockResolvedValueOnce(preview('hash-1', 'will create 2 records'))
    mocks.startWorkflow.mockResolvedValueOnce({ ok: false as const, error: { message: 'This workflow changed since you reviewed it. Review it again.', serverCode: 'WORKFLOW_CHANGED' } })
    mocks.previewRun.mockResolvedValue(preview('hash-2', 'will create 2 records, delete 1 wallet entry'))
    renderHome()
    await user.click(await screen.findByRole('button', { name: 'Use template Invoice and part payment' }))

    const run = await screen.findByRole('button', { name: 'Run this template' })
    await screen.findByText(/will create 2 records in your account/)
    expect(run).toBeDisabled()
    await user.click(screen.getByRole('checkbox', { name: /I agree to the changes listed above/ }))
    await user.click(run)

    expect(mocks.startWorkflow).toHaveBeenCalledWith('action-starter', expect.objectContaining({ acknowledgeEconomicEffects: true, expectedPublishedHash: 'hash-1' }))
    expect(await screen.findByText(/This workflow changed since you reviewed it/)).toBeInTheDocument()
    expect(await screen.findByText(/delete 1 wallet entry in your account/)).toBeInTheDocument()
    expect(screen.getByRole('checkbox', { name: /I agree to the changes listed above/ })).not.toBeChecked()
  })

  it('on a failed step names it, says why, and states the recovery step that ran', async () => {
    const user = userEvent.setup()
    mocks.getExecutionState.mockResolvedValue(ok({
      runId: 'run-1', actionId: 'action-starter', status: 'Succeeded',
      nodeExecutions: [
        { nodeId: 'starter-Open', state: 'Succeeded' },
        { nodeId: 'starter-Pay', state: 'Failed', error: 'gate not met: reads.ok == true' },
        { nodeId: 'starter-Check', state: 'Succeeded' },
      ],
    }))
    const template = { ...STARTER, edges: [...STARTER.edges, { id: 'e3', sourceNodeId: 'starter-Pay', targetNodeId: 'starter-Check', edgeType: 'OnFailure' }] }
    mocks.listPublicActions.mockResolvedValue(ok([template]))
    mocks.request.mockResolvedValue(ok([]))
    render(<WorkflowsHome userId="member-1" onStartFromScratch={vi.fn()} />)
    await user.click(await screen.findByRole('button', { name: /Use template/ }))
    await user.click(await screen.findByRole('button', { name: 'Run this template' }))

    const alert = await screen.findByRole('alert')
    expect(alert).toHaveTextContent('Record the payment did not pass')
    expect(alert).toHaveTextContent('Recovery step "Check the balance" ran')
  })

  it('shows Continue on a paused run and advances from the waiting step', async () => {
    const user = userEvent.setup()
    const waiting = templateAction('wait', 'Instalment plan', 'Intermediate')
    const guide = JSON.parse(waiting.metadata['template.guide'])
    guide.steps.Pay.wait = 'manual'
    waiting.metadata['template.guide'] = JSON.stringify(guide)
    mocks.listPublicActions.mockResolvedValue(ok([waiting]))
    mocks.request.mockResolvedValue(ok([]))
    mocks.startWorkflow.mockResolvedValue(ok({ id: 'run-2', actionId: 'action-wait', status: 'Running', startedAt: '2026-12-01T10:00:00Z' }))
    mocks.getExecutionState.mockResolvedValue(ok({
      runId: 'run-2', actionId: 'action-wait', status: 'Suspended',
      nodeExecutions: [{ nodeId: 'wait-Open', state: 'Succeeded' }, { nodeId: 'wait-Pay', state: 'Succeeded' }, { nodeId: 'wait-Check', state: 'Pending' }],
    }))
    mocks.advance.mockResolvedValue(ok({}))
    render(<WorkflowsHome userId="member-1" onStartFromScratch={vi.fn()} />)
    await user.click(await screen.findByRole('button', { name: /Use template/ }))
    await user.click(await screen.findByRole('button', { name: 'Run this template' }))

    await user.click(await screen.findByRole('button', { name: 'Continue' }))
    expect(mocks.advance).toHaveBeenCalledWith('run-2', 'wait-Pay', expect.objectContaining({ idempotencyKey: expect.any(String) }))
  })
})

describe('rules reference', () => {
  afterEach(cleanup)

  it('lists every rule in the reference, and only those', async () => {
    render(<RulesPanel />)
    await userEvent.click(screen.getByRole('button', { name: 'Rules for building workflows' }))
    const panel = screen.getByRole('region', { name: 'Rules for building workflows' })
    expect(within(panel).getAllByRole('listitem')).toHaveLength(WORKFLOW_RULES.length)
  })

  it.each(WORKFLOW_RULES.filter((rule) => rule.kind === 'publish').map((rule) => [rule.id, rule.sample!] as const))(
    'explains the server message for %s with the rule sentence',
    (ruleId, sample) => {
      const explained = explainValidationMessage(sample)
      expect(explained.ruleId).toBe(ruleId)
      expect(explained.sentence).toBe(WORKFLOW_RULES.find((rule) => rule.id === ruleId)!.sentence)
    },
  )

  it('points a builder warning at its step and leads with the rule sentence', async () => {
    const onFocus = vi.fn()
    render(
      <DagWarningList
        warnings={[{ text: 'Fan-out on "Pay" (2 outgoing Control edges).', ruleId: 'single-next-step', nodeIds: ['n1'] }]}
        nodes={[{ id: 'n1', position: { x: 0, y: 0 }, data: {} } as never]}
        onFocusNode={onFocus}
      />,
    )
    const jump = screen.getByRole('button', { name: /A step can lead to only one next step/ })
    await userEvent.click(jump)
    expect(onFocus).toHaveBeenCalledWith('n1')
  })
})
