'use client'

import { useCallback, useEffect, useState } from 'react'
import { useParams } from 'next/navigation'
import { Button } from '@/components/ui/button'
import { ErrorNotice } from '@/components/oidc/AuthShell'
import { oidcApi, type MemberRunView } from '@/components/oidc/oidcApi'

/** A run an AI assistant started for you: the steps it cannot do, which you approve or cancel here. */
export default function MemberRunPage() {
  const { runId } = useParams<{ runId: string }>()
  const [run, setRun] = useState<MemberRunView | null>(null)
  const [error, setError] = useState<string | null>(null)
  const [busy, setBusy] = useState(false)
  const [done, setDone] = useState<string | null>(null)

  const load = useCallback(async () => {
    const result = await oidcApi.readMemberRun(runId)
    if (result.ok) { setRun(result.value); setError(null) } else setError(result.status === 404 ? 'This run was not found.' : result.message)
  }, [runId])

  useEffect(() => { void load() }, [load])

  async function act(action: () => Promise<{ ok: boolean; message?: string }>, message: string) {
    setBusy(true); setError(null)
    const result = await action()
    setBusy(false)
    if (result.ok) { setDone(message); await load() } else setError(result.message ?? 'That did not work. Try again.')
  }

  const step = run?.waitingForYou[0]
  return (
    <main className="mx-auto w-full max-w-xl space-y-6 p-4 sm:p-8">
      <h1 className="text-2xl font-bold tracking-tight">{run ? run.workflowName : 'Run'}</h1>
      <ErrorNotice message={error} />
      {!run && !error && <p role="status">Loading…</p>}
      {done && <p role="status">{done}</p>}
      {run && !step && <p>Nothing is waiting for you. Status: {run.status}.</p>}
      {run && step && (
        <section aria-labelledby="waiting" className="space-y-4">
          <h2 id="waiting" className="text-lg font-semibold">Waiting for you</h2>
          <p>An AI assistant started this run and cannot do this step itself.</p>
          <dl className="space-y-1 border-y border-border py-3 text-sm">
            <div><dt className="inline font-semibold">Step: </dt><dd className="inline">{step.stepName}</dd></div>
            <div><dt className="inline font-semibold">What happens: </dt><dd className="inline">{step.whatHappens}</dd></div>
          </dl>
          <div className="flex flex-col gap-2 sm:flex-row">
            <Button className="h-11" disabled={busy} onClick={() => void act(() => oidcApi.completeMemberStep(runId, step.executionId), 'Done. The run continues.')}>Approve this step</Button>
            <Button variant="outline" className="h-11" disabled={busy} onClick={() => void act(() => oidcApi.cancelMemberRun(runId), 'The run was stopped.')}>Stop the run</Button>
          </div>
        </section>
      )}
    </main>
  )
}
