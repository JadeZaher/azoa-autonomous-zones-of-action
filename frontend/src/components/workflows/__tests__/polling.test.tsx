import { act, cleanup, render, screen } from '@testing-library/react'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { TemplateRunner } from '../template-runner'
import type { WorkflowTemplate } from '../template-model'

const mocks = vi.hoisted(() => ({ getExecutionState: vi.fn(), previewRun: vi.fn() }))

vi.mock('@/lib/azoa', () => ({
  azoa: { workflow: { getExecutionState: mocks.getExecutionState, previewRun: mocks.previewRun } },
  isOk: (result: { ok: boolean }) => result.ok,
}))
vi.mock('@/components/action-builder/dag-flow', () => ({ DagFlow: () => <div /> }))

const template: WorkflowTemplate = {
  actionId: 'a', templateId: 't', name: 'Plan', outcome: 'o', complexity: 'Starter', needs: [], currency: 'USD',
  situation: 's', events: [], adapt: [], rules: [], steps: {}, nodes: [], edges: [],
}
const running = { ok: true, value: { status: 'Running', nodeExecutions: [] } }
const limited = { ok: false, error: { status: 429, message: 'Too Many Requests' } }

describe('run polling', () => {
  beforeEach(() => { vi.useFakeTimers(); mocks.getExecutionState.mockReset() })
  afterEach(() => { cleanup(); vi.useRealTimers() })

  it('slows down on 429 without showing an error, and stops once the run is finished', async () => {
    mocks.getExecutionState.mockResolvedValueOnce(limited).mockResolvedValue(running)
    render(<TemplateRunner template={template} userId="u" initialRunId="run-1" onBack={() => {}} />)

    await act(async () => { await vi.advanceTimersByTimeAsync(0) })
    expect(mocks.getExecutionState).toHaveBeenCalledTimes(1)

    // After a 429 the next read waits 6 s, not the normal 3 s.
    await act(async () => { await vi.advanceTimersByTimeAsync(3000) })
    expect(mocks.getExecutionState).toHaveBeenCalledTimes(1)
    await act(async () => { await vi.advanceTimersByTimeAsync(3000) })
    expect(mocks.getExecutionState).toHaveBeenCalledTimes(2)
    expect(screen.queryByText(/Too Many Requests/)).not.toBeInTheDocument()

    mocks.getExecutionState.mockResolvedValue({ ok: true, value: { status: 'Succeeded', nodeExecutions: [] } })
    await act(async () => { await vi.advanceTimersByTimeAsync(3000) })
    const reads = mocks.getExecutionState.mock.calls.length
    await act(async () => { await vi.advanceTimersByTimeAsync(60000) })
    expect(mocks.getExecutionState).toHaveBeenCalledTimes(reads)
  })
})
