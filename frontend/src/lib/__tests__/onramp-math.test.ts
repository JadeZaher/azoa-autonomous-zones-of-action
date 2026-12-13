import { expect, it } from 'vitest'
import { daysLeftOfPrice, rateToTokensPerDollar, usdPerTokenToRate, wholeToBase } from '../onramp-math'

it.each([
  ['0.01', 2, '100', '100'],
  ['1', 2, '1', '1'],
  ['0.5', 2, '2', '2'],
  ['0.01', 6, '1000000', '100'],
])('USD %s per token at %i decimals registers %s base units per cent and $1 buys %s tokens', (usd, decimals, rate, perDollar) => {
  expect(usdPerTokenToRate(usd, decimals)).toEqual({ ok: true, value: { unitsPerMinorUnit: rate, exact: true, tokensPerDollar: perDollar } })
})

it('a non-terminating rate is floored, flagged inexact, and never rounded up', () => {
  const conversion = usdPerTokenToRate('0.03', 2)
  expect(conversion.ok && conversion.value.exact).toBe(false)
  expect(conversion.ok && conversion.value.unitsPerMinorUnit).toBe('33.333333333333333333')
})

it.each(['0', '0.00', '-1', '1e2', '', 'abc'])('refuses the price %j', price => {
  expect(usdPerTokenToRate(price, 2).ok).toBe(false)
})

it('budgets are typed in whole tokens: 100B at 2 decimals is 10000000000000 base units', () => {
  expect(wholeToBase('100000000000', 2)).toEqual({ ok: true, value: '10000000000000' })
  expect(wholeToBase('100,000,000,000', 2)).toEqual({ ok: true, value: '10000000000000' })
  expect(wholeToBase('1.5', 2)).toEqual({ ok: true, value: '150' })
  expect(wholeToBase('1.555', 2).ok).toBe(false)
  expect(wholeToBase('-1', 2).ok).toBe(false)
})

it('reads a registered rate back as tokens per dollar and counts days left of the 30-day window', () => {
  expect(rateToTokensPerDollar('100', 2)).toBe('100')
  expect(rateToTokensPerDollar('0.5', 2)).toBe('0.5')
  const now = Date.parse('2026-12-13T00:00:00Z')
  expect(daysLeftOfPrice('2026-12-03T00:00:00Z', now)).toBe(20)
  expect(daysLeftOfPrice('2026-11-01T00:00:00Z', now)).toBeLessThanOrEqual(0)
})
