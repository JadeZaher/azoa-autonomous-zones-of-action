'use client'

import { useCallback, useEffect, useState } from 'react'
import { useParams } from 'next/navigation'
import { Button } from '@/components/ui/button'
import { Checkbox } from '@/components/ui/checkbox'
import { ErrorNotice } from '@/components/oidc/AuthShell'
import { oidcApi, type RunConfirmationView } from '@/components/oidc/oidcApi'
import { scheduleEffect } from '@/lib/async-effect'

/** Your yes before an AI assistant runs a workflow another member published: this run only, or always for this version and app. */
export default function RunConfirmationPage() {
  const { confirmationId } = useParams<{ confirmationId: string }>()
  const [view, setView] = useState<RunConfirmationView | null>(null)
  const [error, setError] = useState<string | null>(null)
  const [busy, setBusy] = useState(false)
  const [always, setAlways] = useState(false)

  const load = useCallback(async () => {
    const result = await oidcApi.readRunConfirmation(confirmationId)
    if (result.ok) { setView(result.value); setError(null) } else setError(result.status === 404 ? 'This request was not found.' : result.message)
  }, [confirmationId])

  useEffect(() => scheduleEffect(() => void load()), [load])

  async function decide(confirm: boolean) {
    setBusy(true); setError(null)
    const result = await oidcApi.decideRunConfirmation(confirmationId, confirm, confirm && always)
    setBusy(false)
    if (!result.ok) setError(result.message)
    await load()
  }

  return (
    <main className="mx-auto w-full max-w-xl space-y-6 p-4 sm:p-8">
      <h1 className="text-2xl font-bold tracking-tight">{view ? `Run a workflow published by ${view.publisherName}?` : 'Run a workflow?'}</h1>
      <ErrorNotice message={error} />
      {!view && !error && <p role="status">Loading…</p>}
      {view && (
        <section aria-label="What you are allowing" className="space-y-3 text-sm">
          <p>Asked by {view.askedBy ? <span className="font-mono font-semibold">{view.askedBy.clientHost}</span> : 'an unknown app'}.</p>
          {!view.stillPublished && <p role="alert">This version is no longer published, so it cannot be allowed.</p>}
          {view.stillPublished && (
            <>
              <p>Steps in version <span className="font-mono">{view.versionHash.slice(0, 12)}</span>: {view.stepKinds.join(', ')}.</p>
              {view.pausesForYou.length > 0
                ? <p>These steps will pause and ask you first: {view.pausesForYou.join(', ')}.</p>
                : <p>No step changes your account; nothing will pause for you.</p>}
            </>
          )}
          <p className="text-xs text-muted-foreground">Named by the workflow&apos;s author: “{view.authorWorkflowName}”. AZOA does not check this name.</p>
          {view.status === 'pending' && view.stillPublished && (
            <>
              <div className="flex items-start gap-3">
                <Checkbox id="always" checked={always} disabled={busy} onCheckedChange={value => setAlways(value === true)} />
                <label htmlFor="always" className="leading-5">Always allow this version for this app (30 days; you can withdraw it under Connected AI tools)</label>
              </div>
              <div className="grid grid-cols-2 gap-2">
                <Button className="h-11" disabled={busy} onClick={() => void decide(true)}>{always ? 'Always allow' : 'Allow this run'}</Button>
                <Button variant="destructive" className="h-11" disabled={busy} onClick={() => void decide(false)}>Decline</Button>
              </div>
            </>
          )}
          {view.status === 'confirmed' && <p role="status">{view.kind === 'standing' ? 'Allowed for this version and app.' : 'Allowed for one run.'}</p>}
          {view.status === 'declined' && <p role="status">Declined.</p>}
          {view.status === 'used' && <p role="status">The run you allowed has started.</p>}
        </section>
      )}
    </main>
  )
}
