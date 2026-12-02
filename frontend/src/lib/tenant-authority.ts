import type { ApiKeyInfo } from 'azoa-sdk'

/** The scope that makes a user a tenant (Core/AzoaScopes.cs `TenantProvision`). */
export const TENANT_PROVISION_SCOPE = 'tenant:provision'

/**
 * Mirrors the server's tenant rule (Helpers/TenantAuthority.cs): a tenant administrator is a user holding an
 * active, unrevoked, unexpired API key that carries the provisioning scope. Presentation only; the server decides.
 */
export function holdsTenantProvisioning(keys: readonly Pick<ApiKeyInfo, 'isActive' | 'revokedAt' | 'expiresAt' | 'scopes'>[], now: Date = new Date()): boolean {
  return keys.some(
    (key) => key.isActive && !key.revokedAt && (!key.expiresAt || new Date(key.expiresAt) > now) && key.scopes.includes(TENANT_PROVISION_SCOPE),
  )
}
