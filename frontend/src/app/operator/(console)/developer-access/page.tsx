'use client'

import { useState } from 'react'
import { Button } from '@/components/ui/button'
import { Input } from '@/components/ui/input'
import { FlatCard, OperatorError, OperatorLoading, OperatorPageHeader, StatusPill, formatOperatorDate } from '@/components/operator/operator-ui'
import { OperatorRequestError, operatorRequest } from '@/lib/operator-client'
import { useOperatorResource } from '@/lib/use-operator-resource'

type RequestStatus = 'pending' | 'approved' | 'declined'

/** `DeveloperAccessQueueItem` from `GET /api/operator/developer-access`. */
interface QueueItem {
  userId: string
  purpose: string
  status: RequestStatus
  requestedAt: string
  decidedAt?: string | null
  decidedBy?: string | null
  decisionReason?: string | null
}

const FILTERS: { status: RequestStatus; label: string }[] = [
  { status: 'pending', label: 'Pending' },
  { status: 'approved', label: 'Approved' },
  { status: 'declined', label: 'Declined' },
]
const REASON_LIMIT = 500
const STEP_UP_MESSAGE = 'Deciding needs a recent operator sign-in. Sign in again, then retry.'

/** Operator queue for developer-access requests; see `app/operator/AGENTS.md` §developer-access. */
export default function OperatorDeveloperAccessPage() {
  const [status, setStatus] = useState<RequestStatus>('pending')
  const queue = useOperatorResource<QueueItem[]>(`developer-access?status=${status}&limit=50`, 'The developer access queue could not be loaded.')
  const [declining, setDeclining] = useState<string | null>(null)
  const [reason, setReason] = useState('')
  const [busy, setBusy] = useState(false)
  const [error, setError] = useState<string | null>(null)
  const [notice, setNotice] = useState<string | null>(null)

  async function decide(item: QueueItem, approve: boolean) {
    setBusy(true); setError(null); setNotice(null)
    try {
      await operatorRequest<QueueItem>(`developer-access/${item.userId}/decision`, {
        method: 'POST',
        body: approve ? { approve } : { approve, reason: reason.trim() },
      })
      setNotice(approve ? 'Request approved. The member can now create API keys.' : 'Request declined. The member sees your reason.')
      setDeclining(null); setReason('')
      await queue.reload()
    } catch (cause) {
      const stepUp = cause instanceof OperatorRequestError && cause.code === 'RECENT_OPERATOR_LOGIN_REQUIRED'
      setError(stepUp ? STEP_UP_MESSAGE : cause instanceof Error ? cause.message : 'The decision could not be recorded.')
    } finally {
      setBusy(false)
    }
  }

  function switchTo(next: RequestStatus) {
    setStatus(next); setDeclining(null); setReason(''); setError(null); setNotice(null)
  }

  const items = queue.data ?? []
  return (
    <div className="space-y-6">
      <OperatorPageHeader
        eyebrow="Node operator"
        title="Developer access"
        description="Members ask for developer access to create API keys and sign in coding tools. Approving grants only that role."
        onRefresh={() => void queue.reload()}
        refreshing={queue.loading}
        refreshLabel="Refresh"
      />
      <div role="group" aria-label="Request status" className="flex flex-wrap gap-2">
        {FILTERS.map(filter => (
          <Button
            key={filter.status}
            type="button"
            variant={filter.status === status ? 'default' : 'outline'}
            aria-pressed={filter.status === status}
            className="min-h-11 rounded-none"
            onClick={() => switchTo(filter.status)}
          >
            {filter.label}
          </Button>
        ))}
      </div>
      {notice && <p role="status" className="text-sm">{notice}</p>}
      {error && <OperatorError message={error} />}
      {queue.error && <OperatorError message={queue.error} onRetry={() => void queue.reload()} />}
      {queue.loading && !queue.data && <OperatorLoading label="Loading requests" />}
      {queue.data && items.length === 0 && (
        <p className="border border-dashed border-border p-6 text-sm text-muted-foreground">No {status} requests.</p>
      )}
      <ul className="space-y-3">
        {items.map(item => (
          <li key={item.userId}>
            <FlatCard className="space-y-3 p-4 text-sm">
              <div className="flex flex-wrap items-start justify-between gap-3">
                <div className="min-w-0 space-y-1">
                  <p className="break-all font-mono text-xs text-muted-foreground">Member {item.userId}</p>
                  <p className="whitespace-pre-wrap break-words">{item.purpose}</p>
                  <p className="text-xs text-muted-foreground">Requested {formatOperatorDate(item.requestedAt)}</p>
                </div>
                <StatusPill tone={item.status === 'pending' ? 'attention' : item.status === 'approved' ? 'ready' : 'neutral'}>{item.status}</StatusPill>
              </div>
              {item.status !== 'pending' && (
                <p className="text-xs text-muted-foreground">
                  Decided {formatOperatorDate(item.decidedAt)}{item.decidedBy ? ` by ${item.decidedBy}` : ''}
                  {item.decisionReason ? `. Reason: ${item.decisionReason}` : ''}
                </p>
              )}
              {item.status === 'pending' && declining !== item.userId && (
                <div className="flex flex-wrap gap-2">
                  <Button className="min-h-11 rounded-none" disabled={busy} onClick={() => void decide(item, true)}>Approve</Button>
                  <Button variant="outline" className="min-h-11 rounded-none" disabled={busy} onClick={() => { setDeclining(item.userId); setReason(''); setError(null) }}>Decline</Button>
                </div>
              )}
              {item.status === 'pending' && declining === item.userId && (
                <form
                  className="flex flex-wrap items-center gap-2"
                  onSubmit={event => { event.preventDefault(); void decide(item, false) }}
                >
                  <Input
                    aria-label={`Reason for declining ${item.userId}`}
                    className="min-h-11 max-w-md flex-1"
                    placeholder="Reason shown to the member"
                    maxLength={REASON_LIMIT}
                    value={reason}
                    disabled={busy}
                    onChange={event => setReason(event.target.value)}
                    autoFocus
                  />
                  <Button type="submit" variant="destructive" className="min-h-11 rounded-none" disabled={busy || !reason.trim()}>Confirm decline</Button>
                  <Button type="button" variant="outline" className="min-h-11 rounded-none" disabled={busy} onClick={() => { setDeclining(null); setReason('') }}>Cancel</Button>
                </form>
              )}
            </FlatCard>
          </li>
        ))}
      </ul>
    </div>
  )
}
