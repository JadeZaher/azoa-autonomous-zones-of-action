'use client'

import { useEffect, useState } from 'react'
import Link from 'next/link'
import { azoa, isOk } from '@/lib/azoa'
import type { InvitationPreview } from 'azoa-sdk'
import { hasBrowserApiOrigin } from '@/lib/runtime-config'
import { authenticatorInviteLink } from '@/lib/invitation-link'
import { OAuthProviderButtons } from '@/lib/oauth-buttons'
import { RegistrationForm } from '@/components/auth/registration-form'
import { buttonVariants } from '@/components/ui/button'
import { Loader2 } from 'lucide-react'

type State = { phase: 'loading' } | { phase: 'invalid' } | { phase: 'unreachable' } | { phase: 'ready'; preview: InvitationPreview }

export default function InvitePage() {
  // The token lives in the URL fragment so it never reaches server logs; it is kept in component state only.
  const [token, setToken] = useState<string | null>(null)
  const [state, setState] = useState<State>({ phase: 'loading' })

  useEffect(() => {
    let active = true
    void (async () => {
      const fragment = decodeURIComponent(window.location.hash.replace(/^#/, '')).trim()
      if (!fragment) { if (active) setState({ phase: 'invalid' }); return }
      if (active) setToken(fragment)
      // No API origin means the call would hit this page's own host and 404: say so rather than call the invite invalid.
      if (!hasBrowserApiOrigin()) { if (active) setState({ phase: 'unreachable' }); return }
      const result = await azoa.api.previewInvitation(fragment)
      if (!active) return
      if (isOk(result)) setState({ phase: 'ready', preview: result.value })
      else setState({ phase: result.error.serverCode === 'INVITATION_INVALID' ? 'invalid' : 'unreachable' })
    })()
    return () => { active = false }
  }, [])

  if (state.phase === 'loading') {
    return <p role="status" className="flex items-center gap-2 text-sm text-muted-foreground"><Loader2 className="h-4 w-4 animate-spin" aria-hidden="true" />Checking your invite…</p>
  }

  if (state.phase === 'unreachable') {
    return (
      <div role="alert" className="space-y-4 text-center lg:text-left">
        <h1 className="text-2xl font-bold tracking-tight">Can&apos;t reach AZOA right now</h1>
        <p className="text-sm text-muted-foreground">Your invite link is untouched. Reload this page in a moment.</p>
        <button type="button" onClick={() => window.location.reload()} className="text-sm font-medium text-primary underline-offset-4 hover:underline">Reload</button>
      </div>
    )
  }

  if (state.phase === 'invalid') {
    return (
      <div role="alert" className="space-y-4 text-center lg:text-left">
        <h1 className="text-2xl font-bold tracking-tight">This invite link is no longer valid</h1>
        <p className="text-sm text-muted-foreground">Ask the node operator for a new one.</p>
        <Link href="/login" className="text-sm font-medium text-primary underline-offset-4 hover:underline">Sign in</Link>
      </div>
    )
  }

  const { preview } = state
  const deepLink = authenticatorInviteLink(token ?? '')

  if (preview.kind === 'node-admin') {
    return (
      <div className="space-y-6">
        <div className="space-y-2 text-center lg:text-left">
          <h1 className="text-2xl font-bold tracking-tight">Join as platform admin</h1>
          <p className="text-sm text-muted-foreground">
            {preview.nodeAdminRole ? `Role: ${preview.nodeAdminRole}. ` : ''}Admin enrolment needs a signing key, which the AZOA Authenticator creates on your device.
          </p>
        </div>
        <a href={deepLink} className={buttonVariants({ className: 'h-11 w-full text-sm font-semibold' })}>Open in AZOA Authenticator</a>
        <p className="text-sm text-muted-foreground">An existing admin activates your key after you enrol.</p>
      </div>
    )
  }

  return (
    <div className="space-y-6">
      <div className="space-y-2 text-center lg:text-left">
        <h1 className="text-2xl font-bold tracking-tight">Create your builder account</h1>
        {preview.displayName && <p className="text-sm text-muted-foreground">Invited as {preview.displayName}</p>}
      </div>
      <RegistrationForm inviteToken={token ?? undefined} emailHint={preview.emailBound ? preview.emailHint : null} onRefused={(code) => { if (code === 'INVITATION_INVALID') setState({ phase: 'invalid' }) }} />
      <OAuthProviderButtons returnTo="/overview" label="or sign up with" inviteToken={token ?? undefined} />
      <a href={deepLink} className={buttonVariants({ variant: 'outline', className: 'h-11 w-full' })}>Open in AZOA Authenticator</a>
    </div>
  )
}
