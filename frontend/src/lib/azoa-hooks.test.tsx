/* eslint-disable @typescript-eslint/no-explicit-any -- cases read differently shaped hook results */
import { act, renderHook, waitFor } from '@testing-library/react'
import { beforeEach, describe, expect, it, vi } from 'vitest'

type Deferred = { resolve: (value: unknown) => void }
const pending: Deferred[] = []
const request = () => new Promise((resolve) => { pending.push({ resolve }) })
const answer = (index: number, value: unknown) => act(async () => { pending[index].resolve({ ok: true, value }); await Promise.resolve() })

vi.mock('./network-context', () => ({ useNetwork: () => ({ networkKey: 'devnet' }) }))
vi.mock('./azoa', () => ({
  isOk: (result: { ok: boolean }) => result.ok,
  safeUnwrap: (result: { value: unknown }) => result.value,
  azoa: {
    wallet: { getBalance: vi.fn(() => request()), getChainInfo: vi.fn(() => request()) },
    portfolio: { getAll: vi.fn(() => request()) },
    api: { listWallets: vi.fn(() => request()) },
    holons: { where: vi.fn(), execute: vi.fn(() => request()) },
  },
}))

import { useBalance, useChainInfo, useHolons, usePortfolio, useWallets } from './azoa-hooks'

// Each case renders one hook with `first` props, then `second` props, and reads the value it exposes.
type HookCase = { useHook: (props: { id: string }) => unknown; read: (result: any) => unknown; first: string; second: string }
const cases: Array<HookCase & { name: string }> = [
  { name: 'useBalance', useHook: (p: { id: string }) => useBalance('algorand', p.id), read: (r: any) => r.balance, first: 'old', second: 'new' },
  { name: 'usePortfolio', useHook: (p: { id: string }) => usePortfolio(p.id), read: (r: any) => r.portfolio, first: 'old', second: 'new' },
  { name: 'useWallets', useHook: (p: { id: string }) => useWallets(p.id), read: (r: any) => r.wallets, first: 'old', second: 'new' },
  { name: 'useHolons', useHook: (p: { id: string }) => useHolons({ userId: p.id }), read: (r: any) => r.holons, first: 'old', second: 'new' },
  { name: 'useChainInfo', useHook: (p: { id: string }) => useChainInfo(p.id), read: (r: any) => r.info, first: 'old', second: 'new' },
]

describe.each(cases)('$name ignores late responses', ({ useHook, read, first, second }) => {
  beforeEach(() => { pending.length = 0 })

  it('a response that lands after unmount sets no state and raises no error', async () => {
    const errors = vi.spyOn(console, 'error').mockImplementation(() => {})
    const { unmount } = renderHook(useHook, { initialProps: { id: first } })
    await waitFor(() => expect(pending).toHaveLength(1))
    unmount()
    await answer(0, ['late'])
    expect(errors).not.toHaveBeenCalled()
  })

  it('when its input changes mid-flight, the old input response does not overwrite the new one', async () => {
    const { result, rerender } = renderHook(useHook, { initialProps: { id: first } })
    await waitFor(() => expect(pending).toHaveLength(1))
    rerender({ id: second })
    await waitFor(() => expect(pending).toHaveLength(2))
    await answer(1, Array.isArray(read(result.current)) ? [{ id: 'new' }] : { name: 'new' })
    const settled = read(result.current)
    await answer(0, Array.isArray(settled) ? [{ id: 'old' }] : { name: 'old' })
    expect(read(result.current)).toEqual(settled)
    expect(JSON.stringify(settled)).toContain('new')
  })
})
