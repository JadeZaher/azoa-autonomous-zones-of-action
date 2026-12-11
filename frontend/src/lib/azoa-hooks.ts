'use client'

import { useState, useEffect, useCallback, useMemo, useRef } from 'react'
import { scheduleEffect } from './async-effect'
import { azoa, isOk, safeUnwrap } from './azoa'
import type { BalanceInfo, HolonResult, PortfolioSummary, ChainBalance } from './azoa'
import { useNetwork } from './network-context'

// Request-token guard: a response applies only if it is the newest request and the hook is still mounted.
export function useLatestRequest() {
  const latest = useRef(0)
  const mounted = useRef(true)
  const begin = useCallback(() => ++latest.current, [])
  const isCurrent = useCallback((token: number) => token === latest.current, [])
  const isMounted = useCallback(() => mounted.current, [])
  const unmount = useCallback(() => {
    mounted.current = false
    latest.current++
  }, [])
  // Bumping the counter on unmount invalidates in-flight requests.
  useEffect(() => {
    mounted.current = true
    return unmount
  }, [unmount])
  return useMemo(() => ({ begin, isCurrent, isMounted }), [begin, isCurrent, isMounted])
}

// ─── useBalance ───

export function useBalance(chain: string, address: string | null, tokenId?: string) {
  const { networkKey } = useNetwork()
  const [balance, setBalance] = useState<BalanceInfo | null>(null)
  const [loading, setLoading] = useState(false)
  const [error, setError] = useState<string | null>(null)
  const request = useLatestRequest()

  const refresh = useCallback(async () => {
    if (!address) return
    const token = request.begin()
    setLoading(true)
    setError(null)
    const result = await azoa.wallet.getBalance(chain, address, tokenId)
    if (!request.isCurrent(token)) return
    if (isOk(result)) {
      setBalance(result.value)
    } else {
      setError(result.error.message)
    }
    setLoading(false)
  }, [chain, address, tokenId, request])

  // `networkKey` is a dep so balances refetch on switch AND once the
  // backend RPC config lands (endpoints may change under the same network).
  useEffect(() => {
    void networkKey
    return scheduleEffect(refresh)
  }, [refresh, networkKey])

  return { balance, loading, error, refresh }
}

// ─── usePortfolio ───

export function usePortfolio(userId: string | null) {
  const { networkKey } = useNetwork()
  const [portfolio, setPortfolio] = useState<PortfolioSummary | null>(null)
  const [loading, setLoading] = useState(false)
  const [error, setError] = useState<string | null>(null)
  const request = useLatestRequest()

  const refresh = useCallback(async () => {
    if (!userId) return
    const token = request.begin()
    setLoading(true)
    setError(null)
    const result = await azoa.portfolio.getAll(userId)
    if (!request.isCurrent(token)) return
    if (isOk(result)) {
      setPortfolio(result.value)
    } else {
      setError(result.error.message)
    }
    setLoading(false)
  }, [userId, request])

  useEffect(() => {
    void networkKey
    return scheduleEffect(refresh)
  }, [refresh, networkKey])

  return { portfolio, loading, error, refresh }
}

// ─── useHolons ───

export function useHolons(filters?: {
  name?: string
  userId?: string
  chainId?: string
  assetType?: string
  isActive?: boolean
}) {
  const [holons, setHolons] = useState<HolonResult[]>([])
  const [loading, setLoading] = useState(false)
  const [error, setError] = useState<string | null>(null)
  const request = useLatestRequest()
  const { name, userId, chainId, assetType, isActive } = filters ?? {}
  const hasFilters = filters !== undefined

  const refresh = useCallback(async () => {
    const token = request.begin()
    setLoading(true)
    setError(null)

    const builder = azoa.holons
    if (hasFilters) {
      builder.where({
        ...(name !== undefined ? { name } : {}),
        ...(userId !== undefined ? { userId } : {}),
        ...(chainId !== undefined ? { chainId } : {}),
        ...(assetType !== undefined ? { assetType } : {}),
        ...(isActive !== undefined ? { isActive } : {}),
      })
    }

    const result = await builder.execute()
    if (!request.isCurrent(token)) return
    if (isOk(result)) {
      setHolons(result.value)
    } else {
      setError(result.error.message)
    }
    setLoading(false)
  }, [hasFilters, name, userId, chainId, assetType, isActive, request])

  useEffect(() => scheduleEffect(refresh), [refresh])

  return { holons, loading, error, refresh }
}

// ─── useChainInfo ───

export function useChainInfo(chain: string) {
  const { networkKey } = useNetwork()
  const [info, setInfo] = useState<Record<string, unknown> | null>(null)
  const [loading, setLoading] = useState(true)
  const [error, setError] = useState<string | null>(null)

  useEffect(() => {
    let cancelled = false
    const fetch = async () => {
      setLoading(true)
      const result = await azoa.wallet.getChainInfo(chain)
      if (cancelled) return
      if (isOk(result)) {
        setInfo(result.value)
      } else {
        setError(result.error.message)
      }
      setLoading(false)
    }
    fetch()
    return () => { cancelled = true }
  }, [chain, networkKey])

  return { info, loading, error }
}

// ─── useWallets ───

export function useWallets(userId: string | null) {
  const [wallets, setWallets] = useState<Array<{ id: string; chainType: string; address: string; label?: string; isDefault: boolean }>>([])
  const [loading, setLoading] = useState(false)
  const [error, setError] = useState<string | null>(null)
  const request = useLatestRequest()

  const refresh = useCallback(async () => {
    if (!userId) return
    const token = request.begin()
    setLoading(true)
    setError(null)
    const result = await azoa.api.listWallets({ userId })
    if (!request.isCurrent(token)) return
    if (isOk(result)) {
      setWallets(result.value)
    } else {
      setError(result.error.message)
    }
    setLoading(false)
  }, [userId, request])

  useEffect(() => scheduleEffect(refresh), [refresh])

  return { wallets, loading, error, refresh }
}
