'use client'

import { useState } from 'react'
import { Button } from '@/components/ui/button'
import { Switch } from '@/components/ui/switch'
import { LeaveSiteDialog } from './LeaveSiteDialog'
import { oidcApi, type MembershipView } from './oidcApi'

const STATUS_LABEL: Record<MembershipView['status'], string> = {
  active: 'Active',
  left: 'You left',
  ended_by_site: 'Ended by the site',
}

/** One site: what it can see, the sharing toggle (non-first-party only) and Leave site. */
export function MembershipRow({ membership, onChanged }: { membership: MembershipView; onChanged: () => void }) {
  const [shareAzoaId, setShareAzoaId] = useState(membership.shareAzoaId)
  const [busy, setBusy] = useState(false)
  const [error, setError] = useState<string | null>(null)
  const [leaving, setLeaving] = useState(false)
  const active = membership.status === 'active'

  async function toggleSharing(next: boolean) {
    setBusy(true); setError(null)
    const result = await oidcApi.setSharing(membership.tenantId, next)
    setBusy(false)
    if (result.ok) setShareAzoaId(next); else setError(result.message)
  }

  async function leave() {
    setBusy(true); setError(null)
    const result = await oidcApi.leaveSite(membership.tenantId)
    setBusy(false)
    if (result.ok) { setLeaving(false); onChanged() } else setError(result.message)
  }

  return (
    <li className="space-y-3 border-b border-border py-4">
      <div className="flex items-start justify-between gap-4">
        <div className="space-y-1">
          <p className="font-semibold">{membership.name}</p>
          {membership.domain && <p className="font-mono text-xs text-muted-foreground">{membership.domain}</p>}
          <p className="text-sm text-muted-foreground">{STATUS_LABEL[membership.status]}</p>
        </div>
        {active && <Button variant="outline" disabled={busy} onClick={() => { setError(null); setLeaving(true) }}>Leave site</Button>}
      </div>
      {active && membership.canSee.length > 0 && (
        <ul aria-label={`What ${membership.name} can see`} className="list-disc pl-6 text-sm">
          {membership.canSee.map(item => <li key={item}>{item}</li>)}
        </ul>
      )}
      {active && !membership.firstParty && (
        <div className="flex items-center gap-3 text-sm">
          <Switch id={`share-${membership.tenantId}`} checked={shareAzoaId} disabled={busy} onCheckedChange={value => void toggleSharing(value)} aria-label={`Let ${membership.name} recognise me across AZOA sites`} />
          <label htmlFor={`share-${membership.tenantId}`}>Recognise me across AZOA sites</label>
        </div>
      )}
      {!leaving && error && <p role="alert" className="text-sm text-destructive">{error}</p>}
      <LeaveSiteDialog membership={membership} open={leaving} busy={busy} error={error} onOpenChange={setLeaving} onConfirm={() => void leave()} />
    </li>
  )
}
