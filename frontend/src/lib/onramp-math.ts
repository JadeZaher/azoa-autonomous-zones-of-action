// Exact decimal conversions for the on-ramp console page (BigInt only, never floats). See `src/app/operator/AGENTS.md` §onramp.

/** Server limit on rate significant digits (C# decimal holds 28). */
const MAX_RATE_DIGITS = 28
const MAX_RATE_FRACTION_DIGITS = 18
/** Server `PriceScheduleLimits.MaxUnitsPerMinorUnit`. */
const MAX_RATE = 10n ** 12n

/** Base units as whole tokens, e.g. `10000000000000` at 2 decimals is `100,000,000,000`. */
export function baseToWhole(baseUnits: string, decimals: number): string {
  if (!/^\d+$/.test(baseUnits) || !Number.isSafeInteger(decimals) || decimals < 0) return baseUnits
  const scale = 10n ** BigInt(decimals)
  const value = BigInt(baseUnits)
  const whole = (value / scale).toLocaleString('en-US')
  const fraction = (value % scale).toString().padStart(decimals, '0').replace(/0+$/, '')
  return fraction ? `${whole}.${fraction}` : whole
}

export type Conversion<T> = { ok: true; value: T } | { ok: false; hint: string }

/** Whole tokens typed by the operator (`"100000000000"`, commas allowed) to base units; refuses more fractional digits than the token has. */
export function wholeToBase(whole: string, decimals: number): Conversion<string> {
  const cleaned = whole.trim().replace(/,/g, '')
  if (!/^\d+(\.\d+)?$/.test(cleaned)) return { ok: false, hint: 'Enter a number of whole tokens, for example 100000000.' }
  const [integer, fraction = ''] = cleaned.split('.')
  if (fraction.length > decimals) return { ok: false, hint: `This token has ${decimals} decimals; use at most ${decimals} digits after the point.` }
  return { ok: true, value: (BigInt(integer) * 10n ** BigInt(decimals) + BigInt(fraction.padEnd(decimals, '0') || '0')).toString() }
}

/** `numerator / denominator` floored to at most `fractionDigits` decimals, trailing zeros trimmed. */
function divideToDecimal(numerator: bigint, denominator: bigint, fractionDigits: number): { text: string; exact: boolean } {
  const scaled = (numerator * 10n ** BigInt(fractionDigits)) / denominator
  const exact = (numerator * 10n ** BigInt(fractionDigits)) % denominator === 0n
  const digits = scaled.toString().padStart(fractionDigits + 1, '0')
  const integer = digits.slice(0, digits.length - fractionDigits)
  const fraction = digits.slice(digits.length - fractionDigits).replace(/0+$/, '')
  return { text: fraction ? `${integer}.${fraction}` : integer, exact }
}

export interface PriceConversion {
  /** Base units per one cent, the exact string the node registers. */
  unitsPerMinorUnit: string
  /** False when the true rate does not terminate and was floored (never rounded up: that would sell units nobody paid for). */
  exact: boolean
  /** Whole tokens one dollar buys, floored to 6 decimals. */
  tokensPerDollar: string
}

/** USD per whole token (`"0.01"`) to base units per cent: `10^decimals / (100 * price)`; at 2 decimals $0.01 gives `"100"`. */
export function usdPerTokenToRate(usdPerToken: string, decimals: number): Conversion<PriceConversion> {
  const cleaned = usdPerToken.trim()
  if (!/^\d+(\.\d+)?$/.test(cleaned)) return { ok: false, hint: 'Enter the price of one token in US dollars, for example 0.01.' }
  const [integer, fraction = ''] = cleaned.split('.')
  const priceScaled = BigInt(integer + fraction)
  if (priceScaled === 0n) return { ok: false, hint: 'The price must be greater than zero.' }
  const numerator = 10n ** BigInt(decimals + fraction.length)
  const denominator = 100n * priceScaled
  const integerDigits = (numerator / denominator).toString().length
  if (numerator / denominator === 0n && numerator * 10n ** BigInt(MAX_RATE_FRACTION_DIGITS) < denominator)
    return { ok: false, hint: 'This price is too high: one cent would buy less than a billionth of a base unit.' }
  if (numerator / denominator > MAX_RATE) return { ok: false, hint: 'This price is too low: the node refuses rates above 1,000,000,000,000 base units per cent.' }
  const rate = divideToDecimal(numerator, denominator, Math.min(MAX_RATE_FRACTION_DIGITS, MAX_RATE_DIGITS - integerDigits))
  const perDollar = divideToDecimal(10n ** BigInt(fraction.length), priceScaled, 6)
  return { ok: true, value: { unitsPerMinorUnit: rate.text, exact: rate.exact, tokensPerDollar: perDollar.text } }
}

const DAY_MS = 86_400_000
/** Server `PriceScheduleLimits.MaxDeclarationAge`. */
export const PRICE_MAX_AGE_DAYS = 30

/** Whole days left before the node refuses to price with a declaration; zero or negative means stale. */
export function daysLeftOfPrice(declaredAt: string, now: number): number {
  return Math.ceil((Date.parse(declaredAt) + PRICE_MAX_AGE_DAYS * DAY_MS - now) / DAY_MS)
}

/** Whole tokens one dollar buys at a registered rate (`"100"` base units per cent at 2 decimals is 100 tokens), floored to 6 decimals. */
export function rateToTokensPerDollar(unitsPerMinorUnit: string, decimals: number): string | null {
  if (!/^\d+(\.\d+)?$/.test(unitsPerMinorUnit)) return null
  const [integer, fraction = ''] = unitsPerMinorUnit.split('.')
  return divideToDecimal(BigInt(integer + fraction) * 100n, 10n ** BigInt(fraction.length + decimals), 6).text
}
