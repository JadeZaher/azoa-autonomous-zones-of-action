import { describe, expect, it } from 'vitest'
import { holdsTenantProvisioning } from '@/lib/tenant-authority'

const NOW = new Date('2026-12-02T00:00:00Z')
const key = (overrides: Partial<Parameters<typeof holdsTenantProvisioning>[0][number]>) =>
  ({ isActive: true, scopes: ['tenant:provision'], ...overrides })

/** The server's rule (Helpers/TenantAuthority.cs): an active, unrevoked, unexpired key with the provisioning scope. */
describe('who is a tenant administrator', () => {
  it.each([
    { name: 'an active provisioning key', keys: [key({})], expected: true },
    { name: 'a key that has not expired yet', keys: [key({ expiresAt: '2027-01-01T00:00:00Z' })], expected: true },
    { name: 'no keys', keys: [], expected: false },
    { name: 'only ordinary scopes', keys: [key({ scopes: ['wallet:manage'] })], expected: false },
    { name: 'a revoked provisioning key', keys: [key({ revokedAt: '2026-11-01T00:00:00Z' })], expected: false },
    { name: 'an inactive provisioning key', keys: [key({ isActive: false })], expected: false },
    { name: 'an expired provisioning key', keys: [key({ expiresAt: '2026-11-01T00:00:00Z' })], expected: false },
  ])('$name -> $expected', ({ keys, expected }) => {
    expect(holdsTenantProvisioning(keys, NOW)).toBe(expected)
  })
})
