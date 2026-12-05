'use client'

import { useCallback, useEffect, useRef, useState } from 'react'
import { useRouter } from 'next/navigation'
import { useAzoaAuth } from '@/lib/azoa-auth'
import { Button } from '@/components/ui/button'
import { AuthShell, ErrorNotice } from '@/components/oidc/AuthShell'
import { ClientHeader } from '@/components/oidc/ClientHeader'
import { ConsentChoices } from '@/components/oidc/ConsentChoices'
import { ConnectorHeader, ConnectorScopes } from '@/components/oidc/ConnectorConsent'
import { navigateToClient, oidcApi, type AuthorizeContext } from '@/components/oidc/oidcApi'
import { requestHref, useOidcRequest } from '@/components/oidc/useOidcRequest'

export default function OidcConsentPage() {
  const state = useOidcRequest()
  const { isAuthenticated, loading } = useAzoaAuth()
  const router = useRouter()
  const [context, setContext] = useState<AuthorizeContext | null>(null)
  const [shareAzoaId, setShareAzoaId] = useState(false)
  const [grantExecute, setGrantExecute] = useState(false)
  const [error, setError] = useState<string | null>(null)
  const [busy, setBusy] = useState(false)
  const autoCompleted = useRef(false)
  const [attempt, setAttempt] = useState(0)

  const ready = state.phase === 'ready' ? state : null

  const finish = useCallback(async (requestId: string, consent: boolean, share: boolean | null, execute = false) => {
    setBusy(true); setError(null)
    const result = await oidcApi.complete(requestId, { consent, shareAzoaId: share, grantExecute: execute })
    if (result.ok && navigateToClient(result.value.redirectUri)) return
    setBusy(false)
    setError(result.ok ? 'The site address could not be opened.' : result.message)
  }, [])

  useEffect(() => {
    if (!ready || loading) return
    if (!isAuthenticated) { router.replace(requestHref('/oidc/login', ready.requestId)); return }
    let live = true
    void oidcApi.readContext(ready.requestId).then(result => {
      if (!live) return
      if (!result.ok) { setError(result.message); return }
      setContext(result.value)
      // Returning member with nothing new to approve: no screen needed.
      if (!result.value.consentRequired && !autoCompleted.current) {
        autoCompleted.current = true
        void finish(ready.requestId, false, null)
      }
    })
    return () => { live = false }
  }, [ready, loading, isAuthenticated, router, finish, attempt])

  function retry() {
    autoCompleted.current = false
    setError(null); setContext(null); setAttempt(count => count + 1)
  }

  async function cancel() {
    if (!ready || busy) return
    setBusy(true); setError(null)
    const result = await oidcApi.deny(ready.requestId)
    if (result.ok && navigateToClient(result.value.redirectUri)) return
    setBusy(false)
    setError(result.ok ? 'The site address could not be opened.' : result.message)
  }

  if (state.phase === 'loading' || loading) return <AuthShell title="Continue"><p role="status">Loading…</p></AuthShell>
  if (state.phase !== 'ready') return <AuthShell title="Continue"><p role="alert">This sign-in request is missing or expired. Return to the site and start again.</p></AuthShell>

  const connector = Boolean(state.request.connector)

  return (
    <AuthShell title={connector ? 'Connect this tool to AZOA?' : 'Continue to this site?'}>
      {connector ? <ConnectorHeader request={state.request} /> : <ClientHeader request={state.request} />}
      <ErrorNotice message={error} />
      {!context && !error && <p role="status">Loading…</p>}
      {context && context.consentRequired && (
        <>
          {connector
            ? <ConnectorScopes request={state.request} context={context} grantExecute={grantExecute} onExecuteChange={setGrantExecute} disabled={busy} />
            : <ConsentChoices context={context} request={state.request} shareAzoaId={shareAzoaId} onShareChange={setShareAzoaId} disabled={busy} />}
          <div className="flex flex-col gap-2">
            <Button className="h-11 w-full" disabled={busy} onClick={() => void finish(state.requestId, true, connector ? null : shareAzoaId, connector && grantExecute)}>
              {busy ? 'Continuing…' : connector ? 'Connect' : 'Continue'}
            </Button>
            <Button variant="outline" className="h-11 w-full" disabled={busy} onClick={() => void cancel()}>Cancel</Button>
          </div>
        </>
      )}
      {context && !context.consentRequired && !error && <p role="status">Signing you in…</p>}
      {error && !(context && context.consentRequired) && (
        <div className="flex flex-col gap-2">
          <Button className="h-11 w-full" disabled={busy} onClick={retry}>Try again</Button>
          <Button variant="outline" className="h-11 w-full" disabled={busy} onClick={() => void cancel()}>Cancel</Button>
        </div>
      )}
    </AuthShell>
  )
}
