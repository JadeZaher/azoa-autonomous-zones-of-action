'use client'

import { useCallback, useEffect, useState } from 'react'
import Link from 'next/link'
import { userFacingMessage } from 'azoa-sdk'
import { azoa, isOk } from '@/lib/azoa'
import { Button, buttonVariants } from '@/components/ui/button'
import { Card, CardContent, CardHeader, CardTitle } from '@/components/ui/card'
import { Label } from '@/components/ui/label'
import { Textarea } from '@/components/ui/textarea'
import { ErrorBanner } from '@/components/shared/error-banner'
import { LoadingSkeleton } from '@/components/shared/loading-skeleton'

const PURPOSE_LIMIT = 500

/** `GET /api/developer-access`: whether the member can create API keys now, and their latest request. */
export interface DeveloperAccessStatus {
  canCreateKeys: boolean
  request: {
    purpose: string
    status: 'pending' | 'approved' | 'declined'
    decisionReason?: string | null
    retryAfter?: string | null
  } | null
}

function RequestForm({ onRequested }: { onRequested: () => void }) {
  const [purpose, setPurpose] = useState('')
  const [submitting, setSubmitting] = useState(false)
  const [error, setError] = useState<string | null>(null)

  const submit = async (event: React.FormEvent) => {
    event.preventDefault()
    setSubmitting(true)
    setError(null)
    const result = await azoa.api.request('POST', '/api/developer-access/requests', { purpose: purpose.trim() })
    if (isOk(result)) onRequested()
    else setError(userFacingMessage(result.error))
    setSubmitting(false)
  }

  return (
    <form onSubmit={submit} className="space-y-3">
      <div className="space-y-1">
        <Label htmlFor="developer-purpose">What are you building?</Label>
        <Textarea
          id="developer-purpose"
          value={purpose}
          onChange={(event) => setPurpose(event.target.value)}
          maxLength={PURPOSE_LIMIT}
          required
        />
      </div>
      {error && <p role="alert" className="text-sm text-destructive">{error}</p>}
      <Button type="submit" disabled={submitting || !purpose.trim()}>
        {submitting ? 'Requesting...' : 'Request developer access'}
      </Button>
    </form>
  )
}

/** The member's one self-serve path to API keys: ask, wait for review, then create a key. */
export default function DeveloperAccessPage() {
  const [status, setStatus] = useState<DeveloperAccessStatus | null>(null)
  const [error, setError] = useState<string | null>(null)

  const load = useCallback(async () => {
    setError(null)
    const result = await azoa.api.request<DeveloperAccessStatus>('GET', '/api/developer-access')
    if (isOk(result)) setStatus(result.value)
    else setError(userFacingMessage(result.error))
  }, [])

  useEffect(() => { void Promise.resolve().then(load) }, [load])

  if (error) return <ErrorBanner message={error} onRetry={() => void load()} />
  if (!status) return <LoadingSkeleton />

  const request = status.request
  const waiting = request?.status === 'pending'
  const declined = request?.status === 'declined'
  const coolingDown = declined && Boolean(request?.retryAfter)

  return (
    <div className="space-y-6">
      <h1 className="text-lg font-semibold tracking-tight">Developer access</h1>
      <Card>
        <CardHeader>
          <CardTitle className="text-sm">
            {status.canCreateKeys ? 'You can create API keys' : waiting ? 'Waiting for review' : declined ? 'Request declined' : 'API keys'}
          </CardTitle>
        </CardHeader>
        <CardContent className="space-y-3">
          {status.canCreateKeys ? (
            <>
              <ol className="list-decimal space-y-1 pl-5 text-sm text-muted-foreground">
                <li>Create an API key for your own scripts.</li>
                <li>
                  Or sign in a coding tool: start the sign-in in the tool, then type its code on the{' '}
                  <Link href="/devkit-pair" className="underline underline-offset-4">coding tool sign-in</Link> page.{' '}
                  <Link href="/developers" className="underline underline-offset-4">Developer guide</Link>
                </li>
              </ol>
              <Link href="/api-keys" className={buttonVariants()}>Create an API key</Link>
            </>
          ) : (
            <>
              {waiting && request && <p className="text-sm text-muted-foreground">{request.purpose}</p>}
              {declined && request?.decisionReason && <p className="text-sm text-muted-foreground">Reason: {request.decisionReason}</p>}
              {coolingDown && request?.retryAfter && (
                <p className="text-sm text-muted-foreground">You can ask again after {new Date(request.retryAfter).toLocaleString()}.</p>
              )}
              {!waiting && !coolingDown && <RequestForm onRequested={() => void load()} />}
            </>
          )}
        </CardContent>
      </Card>
    </div>
  )
}
