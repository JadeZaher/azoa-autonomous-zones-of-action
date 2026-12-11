'use client'

// Android App Link fallback: the mobile app's OIDC redirect. The query carries an authorization code — read once, never logged or stored.
import { useEffect, useRef, useState } from 'react'
import { buttonVariants } from '@/components/ui/button'
import { scheduleEffect } from '@/lib/async-effect'

export default function AppOidcFallbackPage() {
  const [deepLink, setDeepLink] = useState<string | null>(null)
  const queryRef = useRef<string | null>(null)

  useEffect(() => {
    queryRef.current ??= window.location.search
    const query = queryRef.current
    // Drop the code from the address bar and history before anything else can read it.
    if (window.location.search) window.history.replaceState({}, '', window.location.pathname)
    return scheduleEffect(() => setDeepLink(`azoa-auth://oidc${query}`))
  }, [])

  return (
    <div className="space-y-6">
      <meta name="referrer" content="no-referrer" />
      <h1 className="text-2xl font-bold tracking-tight">Open AZOA Authenticator to finish signing in</h1>
      {deepLink && <a href={deepLink} referrerPolicy="no-referrer" className={buttonVariants({ className: 'h-11 w-full text-sm font-semibold' })}>Open AZOA Authenticator</a>}
    </div>
  )
}
