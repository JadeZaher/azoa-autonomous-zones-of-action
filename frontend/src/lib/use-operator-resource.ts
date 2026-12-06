'use client'

import { useCallback, useEffect, useRef, useState } from 'react'
import { OperatorRequestError, operatorRequest } from '@/lib/operator-client'

/** Reads one allowlisted operator path through the BFF; `path === null` reads nothing. */
export function useOperatorResource<T>(path: string | null, fallbackError: string) {
  const [data, setData] = useState<T | null>(null)
  const [error, setError] = useState<string | null>(null)
  const [errorCode, setErrorCode] = useState<string | null>(null)
  const [loading, setLoading] = useState(path !== null)
  // Newest-request token; bumped on unmount and path change so late responses are ignored.
  const latest = useRef(0)
  useEffect(() => () => { latest.current++ }, [path])

  /** Re-reads the path; resolves to the fresh value, or null after recording the error. */
  const reload = useCallback(async (): Promise<T | null> => {
    if (path === null) return null
    const token = ++latest.current
    setLoading(true)
    setError(null)
    setErrorCode(null)
    try {
      const value = await operatorRequest<T>(path)
      if (token !== latest.current) return value
      setData(value)
      return value
    } catch (cause) {
      if (token !== latest.current) return null
      setData(null)
      setError(cause instanceof Error ? cause.message : fallbackError)
      setErrorCode(cause instanceof OperatorRequestError ? cause.code ?? null : null)
      return null
    } finally {
      if (token === latest.current) setLoading(false)
    }
  }, [path, fallbackError])

  useEffect(() => { void reload() }, [reload])
  return { data, error, errorCode, loading, reload }
}

/** Runs one operator mutation; returns the result, or null after recording the refusal. Never reports success itself. */
export function useOperatorMutation() {
  const [busy, setBusy] = useState(false)
  const [error, setError] = useState<string | null>(null)

  const run = useCallback(async <T,>(path: string, method: 'POST' | 'PUT', body: unknown): Promise<T | null> => {
    setBusy(true)
    setError(null)
    try {
      return await operatorRequest<T>(path, { method, body })
    } catch (cause) {
      setError(cause instanceof Error ? cause.message : 'The node did not accept this action.')
      return null
    } finally {
      setBusy(false)
    }
  }, [])

  return { busy, error, setError, run }
}
