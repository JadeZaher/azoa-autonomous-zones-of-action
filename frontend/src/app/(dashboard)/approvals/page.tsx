'use client'

import { useEffect, useState } from 'react'
import Link from 'next/link'
import { ErrorNotice } from '@/components/oidc/AuthShell'
import { oidcApi, type PendingApprovalView } from '@/components/oidc/oidcApi'

/** Action required: every step an assistant-driven run is waiting for you to approve, newest first. */
export default function ActionRequiredPage() {
  const [items, setItems] = useState<PendingApprovalView[] | null>(null)
  const [error, setError] = useState<string | null>(null)

  useEffect(() => {
    void oidcApi.listPendingApprovals().then(result => {
      if (result.ok) setItems(result.value); else setError(result.message)
    })
  }, [])

  return (
    <main className="mx-auto w-full max-w-2xl space-y-6 p-4 sm:p-8">
      <h1 className="text-2xl font-bold tracking-tight">Action required</h1>
      <ErrorNotice message={error} />
      {!items && !error && <p role="status">Loading…</p>}
      {items?.length === 0 && <p className="text-sm text-muted-foreground">Nothing is waiting for you.</p>}
      {items && items.length > 0 && (
        <ul aria-label="Waiting for you" className="divide-y divide-border border-y border-border">
          {items.map(item => (
            <li key={item.approvalId}>
              <Link href={`/approvals/runs/${item.runId}`} className="flex items-start justify-between gap-4 py-4 hover:bg-muted/40">
                <span className="space-y-1">
                  <span className="block text-sm font-semibold">{item.title}</span>
                  <span className="block text-xs text-muted-foreground">
                    {item.askedBy ? item.askedBy.clientHost : 'Unknown app'} · “{item.workflowName}” · until {new Date(item.expiresAt).toLocaleString()}
                  </span>
                </span>
                <span className="shrink-0 text-xs">{item.tier === 'device' ? 'Authenticator' : 'Approve here'}</span>
              </Link>
            </li>
          ))}
        </ul>
      )}
    </main>
  )
}
