'use client'

import { useEffect, useState } from 'react'
import { AuthShell } from '@/components/oidc/AuthShell'
import { scheduleEffect } from '@/lib/async-effect'

const COPY: Record<string, string> = {
  invalid_client: 'This site is not registered with AZOA, so sign-in was stopped.',
  invalid_redirect_uri: 'This site asked to return to an address it has not registered, so sign-in was stopped.',
  retired_client: 'This site no longer uses AZOA sign-in.',
  expired_request: 'This sign-in request expired. Return to the site and start again.',
  server_error: 'Something went wrong on our side. Return to the site and try again.',
}
const FALLBACK = 'Sign-in could not continue. Return to the site and try again.'

/** Fixed copy keyed by code; never echoes the query string and never links onward (the redirect target is untrusted). */
export default function OidcErrorPage() {
  const [code, setCode] = useState<string | null>(null)
  useEffect(() => scheduleEffect(() => { setCode(new URLSearchParams(window.location.search).get('code')) }), [])
  const message = (code && Object.hasOwn(COPY, code) ? COPY[code] : undefined) ?? FALLBACK
  return (
    <AuthShell title="Sign-in stopped">
      <p role="alert">{message}</p>
    </AuthShell>
  )
}
