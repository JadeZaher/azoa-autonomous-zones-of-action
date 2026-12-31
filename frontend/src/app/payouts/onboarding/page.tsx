'use client'

import { useCallback, useEffect, useRef, useState, useSyncExternalStore } from 'react'
import Link from 'next/link'
import { azoa } from '@/lib/azoa'
import { useAzoaAuth } from '@/lib/azoa-auth'
import { readInitialApiUrl } from '@/lib/runtime-config'
import { Button, buttonVariants } from '@/components/ui/button'

interface AzoaResult<T> {
  isError?: boolean
  message?: string | null
  errorMessage?: string | null
  errorCode?: string | null
  result?: T | null
}

interface OnboardingLinkResult {
  url?: string | null
  expiresAt?: string | null
}

type HandoffState =
  | { phase: 'init' }
  | { phase: 'missing-payee' }
  | { phase: 'returned'; payeeId: string }
  | { phase: 'ready'; payeeId: string; claim: string | null }
  | { phase: 'working'; step: string }
  | { phase: 'error'; message: string; payeeId: string; claim: string | null }

function parseErrorMessage(body: AzoaResult<unknown> | null, fallback: string): string {
  const msg = body?.message?.trim() || body?.errorMessage?.trim()
  return msg && msg.length > 0 ? msg : fallback
}

function isSafeHttpsUrl(value: string): boolean {
  try {
    return new URL(value).protocol === 'https:'
  } catch {
    return false
  }
}

type InitialHandoff = {
  state: HandoffState
  loginHref: string
}

const subscribeNever = () => () => {}
const getClientSnapshot = () => true
const getServerSnapshot = () => false

function readInitialHandoff(): InitialHandoff {
  const params = new URLSearchParams(window.location.search)
  const payeeId = params.get('payeeId')?.trim() ?? ''
  const claim = params.get('claim')?.trim() || null
  const returned = params.get('returned') === '1'
  const currentPath = `${window.location.pathname}${window.location.search}`
  const loginHref = `/login?returnTo=${encodeURIComponent(currentPath)}`

  if (!payeeId) return { state: { phase: 'missing-payee' }, loginHref }
  if (returned) return { state: { phase: 'returned', payeeId }, loginHref }
  return { state: { phase: 'ready', payeeId, claim }, loginHref }
}

function OnboardingShell({ children }: { children: React.ReactNode }) {
  return (
    <main className="mx-auto flex min-h-[70vh] max-w-xl items-center px-6 py-12">
      <section className="w-full space-y-5 rounded-lg border bg-card p-6 text-card-foreground shadow-sm">
        <div className="space-y-1">
          <h1 className="text-2xl font-semibold">Payout Onboarding</h1>
          <p className="text-sm text-muted-foreground">
            Connect your payout account securely with Stripe to receive marketplace payouts.
          </p>
        </div>
        {children}
      </section>
    </main>
  )
}

export default function PayeeOnboardingPage() {
  const isClient = useSyncExternalStore(subscribeNever, getClientSnapshot, getServerSnapshot)
  if (!isClient) {
    return (
      <OnboardingShell>
        <p role="status" className="text-sm text-muted-foreground">
          Preparing your onboarding request…
        </p>
      </OnboardingShell>
    )
  }

  return <PayeeOnboardingClient />
}

function PayeeOnboardingClient() {
  const { userId, loading } = useAzoaAuth()
  const [initial] = useState<InitialHandoff>(readInitialHandoff)
  const [overrideState, setState] = useState<HandoffState | null>(null)
  const state = overrideState ?? initial.state
  const loginHref = initial.loginHref
  const strippedUrlRef = useRef(false)
  const autoStartedRef = useRef(false)

  useEffect(() => {
    if (strippedUrlRef.current) return
    strippedUrlRef.current = true

    const params = new URLSearchParams(window.location.search)
    // Strip the one-time claim token from the URL after capturing it so it does not linger
    // in browser history or leak in Referer headers.
    if (params.has('claim')) {
      params.delete('claim')
      const cleanSearch = params.toString()
      const cleanUrl = `${window.location.pathname}${cleanSearch ? `?${cleanSearch}` : ''}${window.location.hash}`
      window.history.replaceState(window.history.state, '', cleanUrl)
    }
  }, [])

  const startOnboarding = useCallback(async (payeeId: string, claim: string | null) => {
    const token = azoa.session.token
    if (!token || !userId) {
      setState({
        phase: 'error',
        payeeId,
        claim,
        message: 'Your session is missing or expired. Please sign in again.',
      })
      return
    }

    let apiUrl: string
    try {
      apiUrl = readInitialApiUrl().replace(/\/+$/, '')
    } catch {
      setState({
        phase: 'error',
        payeeId,
        claim,
        message: 'AZOA API origin is not configured. Please contact support.',
      })
      return
    }

    try {
      setState({ phase: 'working', step: 'Accepting payout invitation…' })
      const acceptRes = await fetch(
        `${apiUrl}/api/commerce/payees/${encodeURIComponent(payeeId)}/accept`,
        {
          method: 'POST',
          headers: {
            Authorization: `Bearer ${token}`,
            'Content-Type': 'application/json',
          },
          body: JSON.stringify(claim ? { claimToken: claim } : {}),
        },
      )
      const acceptBody = (await acceptRes.json().catch(() => null)) as AzoaResult<unknown> | null
      if (!acceptRes.ok || acceptBody?.isError) {
        setState({
          phase: 'error',
          payeeId,
          claim,
          message: parseErrorMessage(acceptBody, 'Unable to accept payee invitation.'),
        })
        return
      }

      setState({ phase: 'working', step: 'Creating secure Stripe onboarding link…' })
      const baseUrl = `${window.location.origin}/payouts/onboarding?payeeId=${encodeURIComponent(payeeId)}`
      const linkRes = await fetch(
        `${apiUrl}/api/commerce/payees/${encodeURIComponent(payeeId)}/onboarding-link`,
        {
          method: 'POST',
          headers: {
            Authorization: `Bearer ${token}`,
            'Content-Type': 'application/json',
          },
          body: JSON.stringify({
            refreshUrl: baseUrl,
            returnUrl: `${baseUrl}&returned=1`,
          }),
        },
      )
      const linkBody = (await linkRes.json().catch(() => null)) as AzoaResult<OnboardingLinkResult> | null
      if (!linkRes.ok || linkBody?.isError) {
        setState({
          phase: 'error',
          payeeId,
          claim,
          message: parseErrorMessage(linkBody, 'Unable to start Stripe onboarding.'),
        })
        return
      }

      const redirectUrl = linkBody?.result?.url?.trim() ?? ''
      if (!isSafeHttpsUrl(redirectUrl)) {
        setState({
          phase: 'error',
          payeeId,
          claim,
          message: 'Received an invalid onboarding URL from the server.',
        })
        return
      }

      window.location.assign(redirectUrl)
    } catch {
      setState({
        phase: 'error',
        payeeId,
        claim,
        message: 'A network error occurred while preparing payout onboarding. Please try again.',
      })
    }
  }, [userId])

  useEffect(() => {
    if (loading || !userId || state.phase !== 'ready' || autoStartedRef.current) return
    autoStartedRef.current = true
    void startOnboarding(state.payeeId, state.claim)
  }, [loading, userId, state, startOnboarding])

  return (
    <OnboardingShell>
      {state.phase === 'init' && (
          <p role="status" className="text-sm text-muted-foreground">
            Preparing your onboarding request…
          </p>
        )}

        {state.phase === 'missing-payee' && (
          <div role="alert" className="space-y-3 rounded-md border border-destructive/40 p-4 text-sm">
            <p className="font-medium">Missing payee identifier</p>
            <p className="text-muted-foreground">
              A <code>payeeId</code> parameter is required. Please return to your marketplace payout
              settings and start setup again.
            </p>
          </div>
        )}

        {state.phase !== 'missing-payee' && state.phase !== 'init' && loading && (
          <p role="status" className="text-sm text-muted-foreground">
            Checking your AZOA session…
          </p>
        )}

        {state.phase !== 'missing-payee' && state.phase !== 'init' && !loading && !userId && (
          <div className="space-y-4">
            <p className="text-sm text-muted-foreground">
              Sign in with your AZOA account to accept this payout invitation and continue to Stripe.
            </p>
            <Link href={loginHref} className={buttonVariants()}>
              Sign in to continue
            </Link>
          </div>
        )}

        {!loading && userId && state.phase === 'returned' && (
          <div className="space-y-4">
            <div role="status" className="space-y-2 rounded-md border p-4 text-sm">
              <p className="font-medium">Payout details submitted</p>
              <p className="text-muted-foreground">
                Stripe is reviewing your details. Return to your marketplace to check live payout
                readiness.
              </p>
            </div>
            <Button variant="outline" onClick={() => void startOnboarding(state.payeeId, null)}>
              Re-open Stripe onboarding
            </Button>
          </div>
        )}

        {!loading && userId && state.phase === 'ready' && (
          <div className="space-y-3">
            <p role="status" className="text-sm text-muted-foreground">
              Starting payout onboarding…
            </p>
            <Button onClick={() => void startOnboarding(state.payeeId, state.claim)}>
              Continue to Stripe
            </Button>
          </div>
        )}

        {!loading && userId && state.phase === 'working' && (
          <p role="status" className="text-sm text-muted-foreground">
            {state.step}
          </p>
        )}

        {!loading && userId && state.phase === 'error' && (
          <div className="space-y-4">
            <div role="alert" className="space-y-2 rounded-md border border-destructive/40 p-4 text-sm">
              <p className="font-medium">Could not start onboarding</p>
              <p className="text-muted-foreground">{state.message}</p>
            </div>
            <Button onClick={() => void startOnboarding(state.payeeId, state.claim)}>
              Try again
            </Button>
          </div>
        )}
    </OnboardingShell>
  )
}
