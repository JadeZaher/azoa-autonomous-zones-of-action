import { NextRequest } from 'next/server'
import { afterEach, describe, expect, it, vi } from 'vitest'
import { proxy } from '@/proxy'

const CANONICAL = 'https://azoa.ardanova.com'

function visit(url: string, headers: Record<string, string | undefined> = {}) {
  const response = proxy(new NextRequest(url, { headers: headers as Record<string, string> }))
  return { status: response.status, location: response.headers.get('location') }
}

afterEach(() => vi.unstubAllEnvs())

describe('canonical host redirect', () => {
  it.each([
    { name: 'the platform domain (behind the proxy)', url: 'http://0.0.0.0:8080/wallets?tab=a#x', headers: { host: '0.0.0.0:8080', 'x-forwarded-host': 'azoa-frontend-production.up.railway.app' }, expected: `${CANONICAL}/wallets?tab=a` },
    { name: 'a foreign Host header', url: 'https://other.example/register', headers: { host: 'other.example' }, expected: `${CANONICAL}/register` },
    { name: 'the root', url: 'https://other.example/', headers: { host: 'other.example' }, expected: `${CANONICAL}/` },
  ])('sends $name to the canonical origin with path and query kept', ({ url, headers, expected }) => {
    vi.stubEnv('PUBLIC_ORIGIN', CANONICAL)
    expect(visit(url, headers)).toEqual({ status: 308, location: expected })
  })

  it.each([
    { name: 'the canonical host', env: CANONICAL, url: `${CANONICAL}/register`, headers: { host: 'azoa.ardanova.com' } },
    { name: 'the canonical host forwarded by the proxy', env: CANONICAL, url: 'http://0.0.0.0:8080/register', headers: { host: '0.0.0.0:8080', 'x-forwarded-host': 'azoa.ardanova.com' } },
    { name: 'any host when PUBLIC_ORIGIN is unset', env: '', url: 'https://other.example/register', headers: { host: 'other.example' } },
    { name: "Railway's health probe on the platform domain", env: CANONICAL, url: 'http://0.0.0.0:8080/api/health', headers: { host: 'azoa-frontend-production.up.railway.app' } },
  ])('serves $name where it is asked', ({ env, url, headers }) => {
    vi.stubEnv('PUBLIC_ORIGIN', env)
    const { status, location } = visit(url, headers)
    expect(location).toBeNull()
    expect(status).toBe(200)
  })
})
