'use client'

import { useCallback, useEffect, useRef, useState } from 'react'
import { scheduleEffect } from '@/lib/async-effect'
import { OperatorRequestError, operatorRequest } from '@/lib/operator-client'

/** Reads one allowlisted operator path through the BFF; `path === null` reads nothing. */
export function useOperatorResource<T>(path: string | null, fallbackError: string) {
  const [dataState, setDataState] = useState<{ path: string; value: T } | null>(null)
  const [errorState, setErrorState] = useState<{ path: string; message: string; code: string | null } | null>(null)
  const [loadingPath, setLoadingPath] = useState<string | null>(path)
  // Newest-request token; bumped on unmount and path change so late responses are ignored.
  const latest = useRef(0)
  useEffect(() => () => { latest.current++ }, [path])

  /** Re-reads the path; resolves to the fresh value, or null after recording the error. */
  const reload = useCallback(async (): Promise<T | null> => {
    if (path === null) return null
    const targetPath = path
    const token = ++latest.current
    setLoadingPath(targetPath)
    setErrorState(null)
    try {
      const value = await operatorRequest<T>(targetPath)
      if (token !== latest.current) return value
      setDataState({ path: targetPath, value })
      return value
    } catch (cause) {
      if (token !== latest.current) return null
      setDataState(null)
      setErrorState({
        path: targetPath,
        message: cause instanceof Error ? cause.message : fallbackError,
        code: cause instanceof OperatorRequestError ? cause.code ?? null : null,
      })
      return null
    } finally {
      if (token === latest.current) {
        setLoadingPath((cur) => (cur === targetPath ? null : cur))
      }
    }
  }, [path, fallbackError])

  useEffect(() => scheduleEffect(reload), [reload])

  const data = path !== null && dataState?.path === path ? dataState.value : null
  const error = path !== null && errorState?.path === path ? errorState.message : null
  const errorCode = path !== null && errorState?.path === path ? errorState.code : null
  const loading = path !== null && loadingPath === path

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
