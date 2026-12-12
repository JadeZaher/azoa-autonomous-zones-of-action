'use client'

import { useCallback, useSyncExternalStore } from 'react'

const CHANGE_EVENT = 'azoa:webmcp-preference'

// Per-user, per-browser opt-in (default off); same localStorage storage as the other settings-page preferences.
export const webMcpPreferenceKey = (userId: string) => `azoa_webmcp_enabled:${userId}`

export function readWebMcpEnabled(userId: string): boolean {
  if (typeof window === 'undefined') return false
  try {
    return window.localStorage.getItem(webMcpPreferenceKey(userId)) === 'true'
  } catch {
    return false
  }
}

export function writeWebMcpEnabled(userId: string, enabled: boolean): void {
  try {
    if (enabled) window.localStorage.setItem(webMcpPreferenceKey(userId), 'true')
    else window.localStorage.removeItem(webMcpPreferenceKey(userId))
  } catch {
    return
  }
  window.dispatchEvent(new Event(CHANGE_EVENT))
}

function subscribe(onChange: () => void): () => void {
  window.addEventListener(CHANGE_EVENT, onChange)
  window.addEventListener('storage', onChange)
  return () => {
    window.removeEventListener(CHANGE_EVENT, onChange)
    window.removeEventListener('storage', onChange)
  }
}

export function useWebMcpEnabled(userId: string | null | undefined): [boolean, (enabled: boolean) => void] {
  const enabled = useSyncExternalStore(
    subscribe,
    () => (userId ? readWebMcpEnabled(userId) : false),
    () => false,
  )
  const setEnabled = useCallback((next: boolean) => { if (userId) writeWebMcpEnabled(userId, next) }, [userId])
  return [enabled, setEnabled]
}
