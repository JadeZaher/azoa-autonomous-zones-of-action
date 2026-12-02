import { http, HttpResponse, type HttpHandler } from 'msw'
import type { UserResponse } from 'azoa-sdk'
import { apiUrl, azoaError, azoaOk } from '../api'
import { requireBearer } from './auth'

/** What `AzoaAuthProvider` reads on mount: the signed-in user's profile and wallets. */
export interface SessionApi {
  handlers: HttpHandler[]
  readonly user: UserResponse
}

/** Role and tenant facts of the signed-in person; the default is an ordinary member with no tenant. */
export interface SessionApiMember { dappRole?: string; ownerTenantId?: string | null; /** Holds an active `tenant:provision` API key. */ tenantAdministrator?: boolean }

export interface SessionApiWallet {
  id: string
  chainType: string
  address: string
  isDefault: boolean
  walletType: string
}

/**
 * Follows `UserController` GET `/api/user/{id}` (owner only; another id is 404 as the IDOR rule
 * answers) and `WalletController` GET `/api/wallet?userId=` (the caller's own wallets).
 */
export function sessionApi(userId: string, wallets: SessionApiWallet[] = [], member: SessionApiMember = {}): SessionApi {
  const user: UserResponse = {
    id: userId, username: 'slice-owner', email: 'slice-owner@example.test', isActive: true,
    dappRole: member.dappRole ?? 'dapp:user', ownerTenantId: member.ownerTenantId ?? null,
  } as UserResponse
  const handlers = [
    http.get(apiUrl('/api/user/:id'), ({ request, params }) =>
      requireBearer(request) ??
      (params.id === userId ? HttpResponse.json(azoaOk(user)) : HttpResponse.json(azoaError('User not found.', 'NOT_FOUND'), { status: 404 }))),
    // `ApiKeyController` GET `/api/apikey`: the caller's own keys; a tenant administrator holds a provisioning key.
    http.get(apiUrl('/api/apikey'), ({ request }) => requireBearer(request) ?? HttpResponse.json(azoaOk(member.tenantAdministrator ? [{
      id: '0f0e0d0c-0b0a-4908-8706-050403020100', name: 'tenant', keyPrefix: 'azoa_tenant', createdDate: '2026-10-18T05:00:00Z',
      expiresAt: null, lastUsedAt: null, revokedAt: null, isActive: true, scopes: 'tenant:provision',
    }] : []))),
    http.get(apiUrl('/api/wallet'), ({ request }) => {
      const denied = requireBearer(request)
      if (denied) return denied
      return new URL(request.url).searchParams.get('userId') === userId
        ? HttpResponse.json(azoaOk(wallets))
        : HttpResponse.json(azoaError('Forbidden.', 'FORBIDDEN'), { status: 403 })
    }),
  ]
  return { handlers, user }
}
