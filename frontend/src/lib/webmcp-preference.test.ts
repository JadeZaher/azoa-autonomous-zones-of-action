import { afterEach, describe, expect, it } from 'vitest'
import { readWebMcpEnabled, writeWebMcpEnabled } from './webmcp-preference'

describe('WebMCP opt-in preference', () => {
  afterEach(() => window.localStorage.clear())

  it('is off by default, per user, and toggles back off', () => {
    expect(readWebMcpEnabled('u1')).toBe(false)
    writeWebMcpEnabled('u1', true)
    expect(readWebMcpEnabled('u1')).toBe(true)
    expect(readWebMcpEnabled('u2')).toBe(false)
    writeWebMcpEnabled('u1', false)
    expect(readWebMcpEnabled('u1')).toBe(false)
  })
})
