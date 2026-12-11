'use client'

import React, {
  createContext,
  useContext,
  useState,
  useEffect,
  useRef,
  useCallback,
  useMemo,
  ReactNode,
} from 'react'
import { azoa, isOk } from './azoa'
import { hasBrowserApiOrigin } from './runtime-config'
import { holdsTenantProvisioning } from './tenant-authority'
import { userFacingMessage } from 'azoa-sdk'
import { registrationErrorMessage, signInErrorMessage } from './account-messages'
import { scheduleEffect } from './async-effect'
import type { AuthProfile } from './azoa'

const EMPTY_WALLETS: WalletEntry[] = []

// ─── Types ───

export type WalletType = 'External' | 'Platform'

/** Normalize walletType from API — handles both string ("External"/"Platform") and integer (0/1) formats */
function normalizeWalletType(raw: unknown): WalletType {
  if (raw === 'External' || raw === 'Platform') return raw
  if (raw === 1) return 'Platform'
  return 'External' // covers 0, null, undefined, or any other value
}

function normalizeWalletEntry(w: any): WalletEntry {
  return {
    ...w,
    walletType: normalizeWalletType(w.walletType),
  }
}

export interface WalletEntry {
  id: string
  chainType: string
  address: string
  label?: string
  isDefault: boolean
  walletType: WalletType
  encryptedPrivateKey?: string
  encryptedSeedPhrase?: string
}

export interface WalletExportData {
  walletId: string
  chainType: string
  address: string
  publicKey?: string
  privateKey: string
  seedPhrase?: string
}

/** What the signed-in person is, read once per session; `loading` until the profile answers. */
export type MemberFacts =
  | { status: 'loading' }
  | { status: 'ready'; dappRole: string; ownerTenantId: string | null; isTenantAdministrator: boolean }

export interface AzoaState {
  /** Role and tenant facts; navigation and pages that serve only tenant administrators read these. */
  member: MemberFacts
  user: AuthProfile | null
  isAuthenticated: boolean
  authLoading: boolean
  userId: string | null
  wallets: WalletEntry[]
  walletsLoading: boolean
  walletsError: string | null
  defaultWallet: WalletEntry | null
  login: (email: string, password: string) => Promise<{ success: boolean; error?: string }>
  register: (params: { username: string; email: string; password: string; inviteToken?: string }) => Promise<{ success: boolean; error?: string; code?: string }>
  logout: () => Promise<void>
  logoutEverywhere: () => Promise<{ success: boolean; error?: string }>
  refreshProfile: () => Promise<void>
  refreshWallets: () => Promise<void>
  setDefaultWallet: (walletId: string) => Promise<void>
  addWallet: (params: { chainType: string; address: string; label?: string; isDefault?: boolean }) => Promise<{ success: boolean; error?: string }>
  removeWallet: (walletId: string) => Promise<{ success: boolean; error?: string }>
  generateWallet: (params: { chainType: string; label?: string; isDefault?: boolean }) => Promise<{ success: boolean; error?: string }>
  connectExternalWallet: (params: { chainType: string; address: string; publicKey?: string; label?: string; isDefault?: boolean }) => Promise<{ success: boolean; error?: string }>
  exportWallet: (walletId: string) => Promise<{ success: boolean; data?: WalletExportData; error?: string }>
  browserWalletAvailable: (chainType: string) => boolean
  getBrowserWalletAddress: (chainType: string) => Promise<string | null>
  connectBrowserWallet: (chainType: string) => Promise<{ success: boolean; address?: string; error?: string }>
}

/** Operator console pages never use the member session (see `app/operator/AGENTS.md`). */
export function isOperatorPath(pathname: string): boolean {
  return pathname === '/operator' || pathname.startsWith('/operator/')
}

const AzoaContext = createContext<AzoaState | undefined>(undefined)
export { AzoaContext }

// ─── Provider ───

export function AzoaProvider({ children }: { children: ReactNode }) {
  const [user, setUser] = useState<AuthProfile | null>(null)
  const [authLoading, setAuthLoading] = useState(true)
  const [walletsByUser, setWalletsByUser] = useState<{ userId: string; items: WalletEntry[] } | null>(null)
  const [walletsLoadingUser, setWalletsLoadingUser] = useState<string | null>(null)
  const [walletsErrorByUser, setWalletsErrorByUser] = useState<{ userId: string; error: string } | null>(null)

  // False once unmounted: late responses must not set state.
  const mounted = useRef(true)
  const walletRequestSeq = useRef(0)
  useEffect(() => {
    mounted.current = true
    return () => {
      mounted.current = false
    }
  }, [])

  // Restore session on mount
  useEffect(() => {
    let cancelled = false
    const restore = async () => {
      // A public page cannot reach the API; keep any stored session instead of failing the profile read and clearing it.
      if (!hasBrowserApiOrigin()) { setAuthLoading(false); return }
      // The operator console has its own cookie session; a stale member session there only produced 401 profile reads.
      if (isOperatorPath(window.location.pathname)) { setAuthLoading(false); return }
      try {
        await azoa.session.restore()
        if (azoa.auth.isAuthenticated) {
          const profileResult = await azoa.auth.getProfile()
          if (cancelled) return
          if (isOk(profileResult)) {
            setUser(profileResult.value)
          } else {
            // Profile fetch failed (e.g., 401 — expired, 404 — deleted)
            // The SDK's 401 retry logic now handles refresh, but if it still fails,
            // we should clear the session.
            await azoa.auth.logout()
          }
        }
      } catch {
        await azoa.auth.logout().catch(() => {})
      } finally {
        if (!cancelled) setAuthLoading(false)
      }
    }
    restore()
    return () => { cancelled = true }
  }, [])

  const userId = azoa.auth.userId
  const userIdRef = useRef(userId)
  useEffect(() => {
    userIdRef.current = userId
  }, [userId])
  const [tenantAdminByUser, setTenantAdminByUser] = useState<{ userId: string; isAdmin: boolean } | null>(null)

  // Tenant administration is a property of the account's API keys, not of the profile; read once per session.
  useEffect(() => {
    if (!userId) return
    let cancelled = false
    void (async () => {
      const keys = await azoa.api.listApiKeys()
      if (!cancelled) {
        setTenantAdminByUser({
          userId,
          isAdmin: isOk(keys) && holdsTenantProvisioning(keys.value),
        })
      }
    })()
    return () => { cancelled = true }
  }, [userId])

  const tenantAdministrator =
    userId && tenantAdminByUser?.userId === userId ? tenantAdminByUser.isAdmin : null

  const member = useMemo<MemberFacts>(
    () => tenantAdministrator === null || !user
      ? { status: 'loading' }
      : { status: 'ready', dappRole: user.dappRole || 'dapp:user', ownerTenantId: user.ownerTenantId ?? null, isTenantAdministrator: tenantAdministrator },
    [tenantAdministrator, user],
  )

  const wallets = useMemo(
    () => (userId && walletsByUser?.userId === userId ? walletsByUser.items : EMPTY_WALLETS),
    [userId, walletsByUser],
  )
  const walletsLoading = userId !== null && walletsLoadingUser === userId
  const walletsError =
    userId && walletsErrorByUser?.userId === userId ? walletsErrorByUser.error : null

  const refreshWallets = useCallback(async () => {
    const seq = ++walletRequestSeq.current
    const targetUserId = userId
    if (!targetUserId) {
      setWalletsByUser(null)
      setWalletsErrorByUser(null)
      setWalletsLoadingUser(null)
      return
    }
    setWalletsLoadingUser(targetUserId)
    setWalletsErrorByUser(null)
    const result = await azoa.api.request<WalletEntry[]>('GET', `/api/wallet?userId=${targetUserId}`)
    if (!mounted.current || seq !== walletRequestSeq.current || userIdRef.current !== targetUserId) return
    if (isOk(result)) setWalletsByUser({ userId: targetUserId, items: result.value.map(normalizeWalletEntry) })
    else setWalletsErrorByUser({ userId: targetUserId, error: result.error.message })
    setWalletsLoadingUser((cur) => (cur === targetUserId ? null : cur))
  }, [userId])

  useEffect(() => (userId ? scheduleEffect(refreshWallets) : undefined), [userId, refreshWallets])

  const refreshProfile = useCallback(async () => {
    if (!azoa.auth.isAuthenticated) return
    const r = await azoa.auth.getProfile()
    if (mounted.current && isOk(r)) setUser(r.value)
  }, [])

  /**
   * Login using the SDK's auth provider.
   */
  const login = useCallback(async (email: string, password: string) => {
    const result = await azoa.auth.login(email, password)
    if (isOk(result)) {
      const profileResult = await azoa.auth.getProfile()
      if (isOk(profileResult)) setUser(profileResult.value)
      return { success: true }
    }
    return { success: false, error: signInErrorMessage(result.error) }
  }, [])

  /**
   * Register + auto-login via SDK.
   */
  const register = useCallback(async (params: { username: string; email: string; password: string; inviteToken?: string }) => {
    const result = await azoa.auth.register({
      username: params.username,
      email: params.email,
      password: params.password,
      ...(params.inviteToken ? { inviteToken: params.inviteToken } : {}),
    })
    if (isOk(result)) {
      const profileResult = await azoa.auth.getProfile()
      if (isOk(profileResult)) setUser(profileResult.value)
      return { success: true }
    }
    return { success: false, error: registrationErrorMessage(result.error), code: result.error.serverCode }
  }, [])

  const logout = useCallback(async () => {
    walletRequestSeq.current++
    await azoa.auth.logout()
    setUser(null); setTenantAdminByUser(null); setWalletsByUser(null); setWalletsErrorByUser(null); setWalletsLoadingUser(null)
  }, [])

  /**
   * Server-side "logout everywhere": invalidates every live JWT for this
   * user, then clears the local session (same effect as `logout` locally).
   */
  const logoutEverywhere = useCallback(async () => {
    walletRequestSeq.current++
    const result = await azoa.auth.logoutEverywhere()
    setUser(null); setTenantAdminByUser(null); setWalletsByUser(null); setWalletsErrorByUser(null); setWalletsLoadingUser(null)
    if (isOk(result)) return { success: true }
    return { success: false, error: userFacingMessage(result.error) }
  }, [])

  const setDefaultWallet = useCallback(async (walletId: string) => {
    const result = await azoa.api.request('POST', `/api/wallet/${walletId}/set-default`)
    if (isOk(result)) await refreshWallets()
  }, [refreshWallets])

  const addWallet = useCallback(async (params: { chainType: string; address: string; label?: string; isDefault?: boolean }) => {
    if (!userId) return { success: false, error: 'No user ID' }
    const result = await azoa.api.request('POST', '/api/wallet', {
      userId, chainType: params.chainType, address: params.address.trim(),
      label: params.label?.trim() || undefined, isDefault: params.isDefault ?? false,
      walletType: 'External',
    })
    if (isOk(result)) { await refreshWallets(); return { success: true } }
    return { success: false, error: userFacingMessage(result.error) }
  }, [userId, refreshWallets])

  const removeWallet = useCallback(async (walletId: string) => {
    const result = await azoa.api.request('DELETE', `/api/wallet/${walletId}`)
    if (isOk(result)) { await refreshWallets(); return { success: true } }
    return { success: false, error: userFacingMessage(result.error) }
  }, [refreshWallets])

  // ─── New: Generate wallet on-platform ───

  const generateWallet = useCallback(async (params: { chainType: string; label?: string; isDefault?: boolean }) => {
    if (!userId) return { success: false, error: 'No user ID' }
    const result = await azoa.api.request('POST', '/api/wallet/generate', {
      chainType: params.chainType,
      label: params.label?.trim() || undefined,
      isDefault: params.isDefault ?? false,
    })
    if (isOk(result)) { await refreshWallets(); return { success: true } }
    return { success: false, error: userFacingMessage(result.error) }
  }, [userId, refreshWallets])

  // ─── New: Connect external wallet ───

  const connectExternalWallet = useCallback(async (params: { chainType: string; address: string; publicKey?: string; label?: string; isDefault?: boolean }) => {
    if (!userId) return { success: false, error: 'No user ID' }
    const result = await azoa.api.request('POST', '/api/wallet/connect', {
      chainType: params.chainType,
      address: params.address.trim(),
      publicKey: params.publicKey,
      label: params.label?.trim() || undefined,
      isDefault: params.isDefault ?? false,
    })
    if (isOk(result)) { await refreshWallets(); return { success: true } }
    return { success: false, error: userFacingMessage(result.error) }
  }, [userId, refreshWallets])

  // ─── New: Export wallet private key ───

  const exportWallet = useCallback(async (walletId: string): Promise<{ success: boolean; data?: WalletExportData; error?: string }> => {
    const result = await azoa.api.request<WalletExportData>('POST', `/api/wallet/${walletId}/export`)
    if (isOk(result)) return { success: true, data: result.value }
    return { success: false, error: userFacingMessage(result.error) }
  }, [])

  // ─── Browser wallet detection & connection ───

  const browserWalletAvailable = useCallback((chainType: string): boolean => {
    if (typeof window === 'undefined') return false
    const ct = chainType.toLowerCase()
    if (ct === 'ethereum' || ct === 'eth') {
      return typeof (window as any).ethereum !== 'undefined'
    }
    if (ct === 'algorand' || ct === 'algo') {
      return typeof (window as any).algorand !== 'undefined' ||
             typeof (window as any).myAlgoWallet !== 'undefined' ||
             typeof (window as any).PeraWallet !== 'undefined'
    }
    if (ct === 'solana') {
      return typeof (window as any).solana !== 'undefined' ||
             typeof (window as any).phantom !== 'undefined'
    }
    return false
  }, [])

  const getBrowserWalletAddress = useCallback(async (chainType: string): Promise<string | null> => {
    if (typeof window === 'undefined') return null
    const ct = chainType.toLowerCase()

    try {
      if (ct === 'ethereum' || ct === 'eth') {
        const eth = (window as any).ethereum
        if (!eth) return null
        const accounts: string[] = await eth.request({ method: 'eth_accounts' })
        return accounts?.[0] ?? null
      }
      if (ct === 'algorand' || ct === 'algo') {
        const algo = (window as any).algorand
        if (algo?.accounts?.length) return algo.accounts[0]
        if ((window as any).PeraWallet) return null // need to connect first
        return null
      }
      if (ct === 'solana') {
        const sol = (window as any).solana ?? (window as any).phantom
        if (!sol) return null
        if (sol.publicKey) return sol.publicKey.toString()
        // Some wallets expose connected address differently
        const resp = await sol.connect({ onlyIfTrusted: true }).catch(() => null)
        return resp?.publicKey?.toString() ?? null
      }
    } catch { return null }
    return null
  }, [])

  const connectBrowserWallet = useCallback(async (chainType: string): Promise<{ success: boolean; address?: string; error?: string }> => {
    if (typeof window === 'undefined') return { success: false, error: 'Not in browser' }
    const ct = chainType.toLowerCase()

    try {
      if (ct === 'ethereum' || ct === 'eth') {
        const eth = (window as any).ethereum
        if (!eth) return { success: false, error: 'No Ethereum wallet detected (MetaMask, etc.)' }
        const accounts: string[] = await eth.request({ method: 'eth_requestAccounts' })
        if (!accounts?.[0]) return { success: false, error: 'No accounts returned' }
        return { success: true, address: accounts[0] }
      }
      if (ct === 'algorand' || ct === 'algo') {
        const algo = (window as any).algorand
        if (algo?.connect) {
          const result = await algo.connect()
          return { success: true, address: result?.address ?? result?.accounts?.[0] }
        }
        // PeraWallet / MyAlgo
        const pera = (window as any).PeraWallet
        if (pera?.connect) {
          const result = await pera.connect()
          return { success: true, address: result?.address ?? result?.accounts?.[0] }
        }
        return { success: false, error: 'No Algorand wallet detected (Pera, MyAlgo, etc.)' }
      }
      if (ct === 'solana') {
        const sol = (window as any).solana ?? (window as any).phantom
        if (!sol?.connect) return { success: false, error: 'No Solana wallet detected (Phantom, Solflare, etc.)' }
        const result = await sol.connect()
        return { success: true, address: result?.publicKey?.toString() }
      }
      return { success: false, error: `Unsupported chain: ${chainType}` }
    } catch (e: unknown) {
      return { success: false, error: e instanceof Error ? e.message : 'Connection failed' }
    }
  }, [])

  const defaultWallet = useMemo(() => wallets.find(w => w.isDefault) ?? wallets[0] ?? null, [wallets])

  const value = useMemo<AzoaState>(() => ({
    member, user, isAuthenticated: azoa.auth.isAuthenticated, authLoading, userId,
    wallets, walletsLoading, walletsError, defaultWallet,
    login, register, logout, logoutEverywhere, refreshProfile, refreshWallets, setDefaultWallet, addWallet, removeWallet,
    generateWallet, connectExternalWallet, exportWallet,
    browserWalletAvailable, getBrowserWalletAddress, connectBrowserWallet,
  }), [member, user, authLoading, userId, wallets, walletsLoading, walletsError, defaultWallet, login, register, logout, logoutEverywhere, refreshProfile, refreshWallets, setDefaultWallet, addWallet, removeWallet, generateWallet, connectExternalWallet, exportWallet, browserWalletAvailable, getBrowserWalletAddress, connectBrowserWallet])

  return <AzoaContext.Provider value={value}>{children}</AzoaContext.Provider>
}

export function useAzoa() {
  const ctx = useContext(AzoaContext)
  if (!ctx) throw new Error('useAzoa must be used within an AzoaProvider')
  return ctx
}

export function useWalletForChain(chain?: string) {
  const { wallets, defaultWallet } = useAzoa()
  if (!chain) return defaultWallet
  return wallets.find(w => w.chainType.toLowerCase() === chain.toLowerCase()) ?? defaultWallet
}
