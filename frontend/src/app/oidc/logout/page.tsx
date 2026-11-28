'use client'

import { useEffect, useRef, useState } from 'react'
import { useAzoaAuth } from '@/lib/azoa-auth'
import { AuthShell } from '@/components/oidc/AuthShell'
import { navigateToClient, oidcApi } from '@/components/oidc/oidcApi'

export default function OidcLogoutPage() {
  const { logout } = useAzoaAuth()
  const started = useRef(false)
  const [done, setDone] = useState(false)

  useEffect(() => {
    if (started.current) return
    started.current = true
    void (async () => {
      await logout().catch(() => {})
      const requestId = new URLSearchParams(window.location.search).get('request')
      if (requestId) {
        const result = await oidcApi.completeEndSession(requestId)
        if (result.ok && result.value.redirectUri && navigateToClient(result.value.redirectUri)) return
      }
      setDone(true)
    })()
  }, [logout])

  return (
    <AuthShell title="Signing out">
      <p role="status">{done ? 'You are signed out of AZOA.' : 'Signing you out…'}</p>
    </AuthShell>
  )
}
