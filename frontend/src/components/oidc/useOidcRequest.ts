'use client'

import { useEffect, useState } from 'react'
import { scheduleEffect } from '@/lib/async-effect'
import { oidcApi, type AuthorizeRequestPublic } from './oidcApi'

export type OidcRequestState =
  | { phase: 'loading' }
  | { phase: 'missing' }
  | { phase: 'expired' }
  | { phase: 'ready'; requestId: string; request: AuthorizeRequestPublic }

/** Reads `?request=<id>` and the public authorize-request subset; any refusal means expired. */
export function useOidcRequest(): OidcRequestState {
  const [state, setState] = useState<OidcRequestState>({ phase: 'loading' })
  useEffect(() => {
    const requestId = new URLSearchParams(window.location.search).get('request')
    if (!requestId) return scheduleEffect(() => setState({ phase: 'missing' }))
    let live = true
    void oidcApi.readRequest(requestId).then(result => {
      if (!live) return
      setState(result.ok ? { phase: 'ready', requestId, request: result.value } : { phase: 'expired' })
    })
    return () => { live = false }
  }, [])
  return state
}

export function requestHref(path: string, requestId: string) {
  return `${path}?request=${encodeURIComponent(requestId)}`
}
