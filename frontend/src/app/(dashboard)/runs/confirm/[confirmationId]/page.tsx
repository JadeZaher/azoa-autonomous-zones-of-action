'use client'

import { useCallback, useEffect, useState } from 'react'
import { useParams } from 'next/navigation'
import { Button } from '@/components/ui/button'
import { ErrorNotice } from '@/components/oidc/AuthShell'
import { oidcApi, type RunConfirmationView } from '@/components/oidc/oidcApi'

/** Your one-time yes before an AI assistant runs a workflow someone else published (this exact version only). */
export default function RunConfirmationPage() {
  const { confirmationId } = useParams<{ confirmationId: string }>()
  const [view, setView] = useState<RunConfirmationView | null>(null)
  const [error, setError] = useState<string | null>(null)
  const [busy, setBusy] = useState(false)

  const load = useCallback(async () => {
    const result = await oidcApi.readRunConfirmation(confirmationId)
    if (result.ok) { setView(result.value); setError(null) } else setError(result.status === 404 ? 'This request was not found.' : result.message)
  }, [confirmationId])

  useEffect(() => { void load() }, [load])

  async function decide(confirm: boolean) {
    setBusy(true); setError(null)
    const result = await oidcApi.decideRunConfirmation(confirmationId, confirm)
    setBusy(false)
    if (result.ok) await load(); else setError(result.message)
  }

  return (
    <main className="mx-auto w-full max-w-xl space-y-6 p-4 sm:p-8">
      <h1 className="text-2xl font-bold tracking-tight">{view ? `Run “${view.workflowName}”?` : 'Run a workflow?'}</h1>
      <ErrorNotice message={error} />
      {!view && !error && <p role="status">Loading…</p>}
      {view && (
        <section aria-label="What you are confirming" className="space-y-3 text-sm">
          <p>Published by <span className="font-semibold">{view.publisherName}</span>. An AI assistant asked to run it for you.</p>
          {view.asksYouFirst.length > 0
            ? (<><p>It will ask you first before it:</p><ul className="list-disc pl-6">{[...new Set(view.asksYouFirst)].map(item => <li key={item}>{item}</li>)}</ul></>)
            : <p>It only reads and computes; nothing in your account changes.</p>}
          <p className="text-muted-foreground">This covers this version only (<span className="font-mono">{view.versionHash.slice(0, 12)}</span>). A changed workflow asks again.</p>
          {view.status === 'pending' && (
            <div className="flex flex-col gap-2 sm:flex-row">
              <Button className="h-11" disabled={busy} onClick={() => void decide(true)}>Allow this run</Button>
              <Button variant="outline" className="h-11" disabled={busy} onClick={() => void decide(false)}>Decline</Button>
            </div>
          )}
          {view.status === 'confirmed' && <p role="status">Allowed. The assistant can start it now.</p>}
          {view.status === 'declined' && <p role="status">Declined.</p>}
        </section>
      )}
    </main>
  )
}
