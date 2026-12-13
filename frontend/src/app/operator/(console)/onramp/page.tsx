"use client"

import { useCallback, useEffect, useRef, useState } from 'react'
import Link from 'next/link'
import type { PlatformTokenState } from 'azoa-sdk'
import { scheduleEffect } from '@/lib/async-effect'
import { OperatorRequestError, operatorRequest } from '@/lib/operator-client'
import { baseToWhole, daysLeftOfPrice, PRICE_MAX_AGE_DAYS, rateToTokensPerDollar, usdPerTokenToRate, wholeToBase } from '@/lib/onramp-math'
import { Button } from '@/components/ui/button'
import { Input } from '@/components/ui/input'
import { Label } from '@/components/ui/label'

/** Wire shapes of `ReservePartitionsView`, `PriceScheduleResponse` and `OperatorCheckoutCapabilities`; amounts are base-unit strings. */
type Partition = { name: string; declared: string; issued: string; held: string; returned: string; available: string }
type Partitions = { assetId: string; unitName: string; decimals: number; totalSupply: string; version: number; partitions: Partition[] }
type PriceVersion = { chainType: string; assetId: string; currencyCode: string; version: number; unitsPerMinorUnit: string; source: string;
  note?: string | null; status: string; declaredAt: string; registeredAt: string }
type Capabilities = { rail: { providerKey: string; available: boolean; missingConfigurationKeys: string[]; unavailableReason?: string | null }
  nodeCredit: { canCredit: boolean; detail: string; operatorAction: string } }

const ON_RAMP = 'on-ramp'
const SIGN_IN_AGAIN_CODES = ['STALE_OPERATOR_SESSION', 'RECENT_OPERATOR_LOGIN_REQUIRED']
const SOURCE_MAX_LENGTH = 128
const NOTE_MAX_LENGTH = 300
/** Committed budget per the reserve ledger: issued + held - returned. */
const committedOf = (partition: Partition) => BigInt(partition.issued) + BigInt(partition.held) - BigInt(partition.returned)

type Loaded = { loadedAt: number; token: PlatformTokenState; partitions: Partitions | null; price: PriceVersion | null; versions: PriceVersion[]; capabilities: Capabilities | null }

export default function OnRampPage() {
  const alive = useRef(true)
  const lock = useRef(false)
  const [loaded, setLoaded] = useState<Loaded | null>(null)
  const [sectionErrors, setSectionErrors] = useState<Record<string, string>>({})
  const [busy, setBusy] = useState(false)
  const [error, setError] = useState<string | null>(null)
  const [notice, setNotice] = useState<string | null>(null)
  const [signInAgain, setSignInAgain] = useState(false)
  const [budget, setBudget] = useState('')
  const [budgetRetyped, setBudgetRetyped] = useState('')
  const [usdPerToken, setUsdPerToken] = useState('')
  const [source, setSource] = useState('')
  const [note, setNote] = useState('')

  const load = useCallback(async () => {
    const errors: Record<string, string> = {}
    const message = (failure: unknown) => (failure instanceof Error ? failure.message : 'Unavailable.')
    try {
      const token = await operatorRequest<PlatformTokenState>('platform-token')
      const { chainType, assetId } = token.definition
      const price = `onramp/price-schedule/${encodeURIComponent(chainType)}/${encodeURIComponent(assetId)}`
      const [partitions, current, versions, capabilities] = await Promise.allSettled([
        operatorRequest<Partitions>('onramp/partitions'),
        operatorRequest<PriceVersion>(price),
        operatorRequest<PriceVersion[]>(`${price}/versions?limit=20`),
        operatorRequest<Capabilities>('onramp/checkout-capabilities'),
      ])
      if (partitions.status === 'rejected') errors.partitions = message(partitions.reason)
      // "No price registered yet" is a 404 and a state, not a failure.
      if (current.status === 'rejected' && !(current.reason instanceof OperatorRequestError && current.reason.status === 404)) errors.price = message(current.reason)
      if (versions.status === 'rejected') errors.versions = message(versions.reason)
      if (capabilities.status === 'rejected') errors.capabilities = message(capabilities.reason)
      if (!alive.current) return
      setSectionErrors(errors)
      setLoaded({
        loadedAt: Date.now(),
        token,
        partitions: partitions.status === 'fulfilled' ? partitions.value : null,
        price: current.status === 'fulfilled' ? current.value : null,
        versions: versions.status === 'fulfilled' ? versions.value : [],
        capabilities: capabilities.status === 'fulfilled' ? capabilities.value : null,
      })
    } catch (failure) {
      if (alive.current) { setSectionErrors({ token: message(failure) }); setLoaded(null) }
    }
  }, [])

  useEffect(() => {
    alive.current = true
    const cancel = scheduleEffect(() => void load())
    return () => { cancel(); alive.current = false }
  }, [load])

  async function run(work: () => Promise<void>) {
    if (lock.current) return
    lock.current = true; setBusy(true); setError(null); setNotice(null); setSignInAgain(false)
    try { await work() }
    catch (failure) {
      if (!alive.current) return
      const code = failure instanceof OperatorRequestError ? failure.code : undefined
      if (code && SIGN_IN_AGAIN_CODES.includes(code)) { setSignInAgain(true); setError('Sign in again to confirm this sensitive action, then retry.') }
      else setError(failure instanceof Error ? failure.message : 'The request failed.')
    }
    finally { lock.current = false; if (alive.current) setBusy(false) }
  }

  const decimals = loaded?.token.definition.decimals ?? 0
  const unitName = loaded?.token.definition.unitName ?? ''
  const partitions = loaded?.partitions ?? null
  const onRamp = partitions?.partitions.find(partition => partition.name === ON_RAMP) ?? null

  // Budget form: typed in whole tokens, converted with the server's decimals.
  const budgetBase = budget.trim() ? wholeToBase(budget, decimals) : null
  let budgetHint: string | null = null
  if (budgetBase && !budgetBase.ok) budgetHint = budgetBase.hint
  else if (budgetBase?.ok && partitions) {
    const requested = BigInt(budgetBase.value)
    const others = partitions.partitions.filter(partition => partition.name !== ON_RAMP).reduce((sum, partition) => sum + BigInt(partition.declared), 0n)
    if (onRamp && requested < committedOf(onRamp))
      budgetHint = `Below what is already committed (${baseToWhole(committedOf(onRamp).toString(), decimals)} ${unitName}); the node will refuse it.`
    else if (requested + others > BigInt(partitions.totalSupply))
      budgetHint = `Over the supply: at most ${baseToWhole((BigInt(partitions.totalSupply) - others).toString(), decimals)} ${unitName} remain unbudgeted.`
  }
  const budgetReady = !!budgetBase?.ok && !budgetHint && budgetRetyped.trim() === budget.trim()

  // Price form: USD per whole token to base units per cent.
  const priceConversion = usdPerToken.trim() ? usdPerTokenToRate(usdPerToken, decimals) : null
  const priceReady = !!priceConversion?.ok && source.trim().length > 0 && !!loaded

  async function saveBudget() {
    if (!budgetBase?.ok) return
    const result = await operatorRequest<Partitions>('onramp/partitions', { method: 'POST', body: { partitions: { [ON_RAMP]: budgetBase.value } } })
    if (!alive.current) return
    setLoaded(current => (current ? { ...current, partitions: result } : current))
    setSectionErrors(({ partitions: _dropped, ...rest }) => rest)
    setBudget(''); setBudgetRetyped('')
    setNotice(`On-ramp budget is now ${budget.trim()} ${unitName} (${budgetBase.value} base units).`)
  }

  async function savePrice() {
    if (!priceConversion?.ok || !loaded) return
    const { chainType, assetId } = loaded.token.definition
    const result = await operatorRequest<PriceVersion>('onramp/price-schedule', { method: 'POST', body: {
      chainType, assetId, currencyCode: 'USD', unitsPerMinorUnit: priceConversion.value.unitsPerMinorUnit, source: source.trim(),
      ...(note.trim() ? { note: note.trim() } : {}), ...(loaded.price ? { expectedCurrentVersion: loaded.price.version } : {}) } })
    if (!alive.current) return
    setNotice(`Registered price version ${result.version}: ${result.unitsPerMinorUnit} base units per cent.`)
    setUsdPerToken(''); setNote('')
    await load()
  }

  const price = loaded?.price ?? null
  const daysLeft = price ? daysLeftOfPrice(price.declaredAt, loaded?.loadedAt ?? 0) : null

  return <main className="space-y-5">
    <h1 className="text-2xl font-semibold">On-ramp</h1>
    {sectionErrors.token && <p role="alert" className="text-destructive">{sectionErrors.token}</p>}
    {error && <p role="alert" className="text-destructive">{error}{signInAgain && <> <Link className="underline" href="/operator/login">Sign in</Link></>}</p>}
    {notice && <p role="status">{notice}</p>}
    {loaded && <>
      <section className="space-y-2 rounded border p-4" aria-label="Card payments readiness">
        <h2 className="font-semibold">Readiness</h2>
        {sectionErrors.capabilities && <p role="alert" className="text-destructive">{sectionErrors.capabilities}</p>}
        {loaded.capabilities && <>
          <p>{loaded.capabilities.rail.available ? 'Card rail configured.' : `Card rail unavailable: ${loaded.capabilities.rail.unavailableReason ?? 'not configured'}.`}
            {loaded.capabilities.rail.missingConfigurationKeys.length > 0 && <> Missing: {loaded.capabilities.rail.missingConfigurationKeys.join(', ')}.</>}</p>
          <p>{loaded.capabilities.nodeCredit.canCredit ? 'This node can credit a cleared payment.'
            : `This node cannot credit a cleared payment: ${loaded.capabilities.nodeCredit.detail} ${loaded.capabilities.nodeCredit.operatorAction}`}</p>
        </>}
      </section>

      <section className="space-y-3 rounded border p-4" aria-label="On-ramp budget">
        <h2 className="font-semibold">Reserve partitions ({loaded.token.definition.name}, {unitName} on {loaded.token.definition.chainType}, {decimals} decimals)</h2>
        {sectionErrors.partitions && <p role="alert" className="text-destructive">{sectionErrors.partitions}</p>}
        {partitions && <>
          {partitions.partitions.length === 0 ? <p>No partitions are declared yet.</p> : <table className="w-full text-left text-sm">
            <thead><tr><th>Partition</th><th>Budget</th><th>Committed</th><th>Available</th></tr></thead>
            <tbody>{partitions.partitions.map(partition => <tr key={partition.name}>
              <td>{partition.name}</td>
              <td>{baseToWhole(partition.declared, decimals)} {unitName} <span className="text-muted-foreground">({partition.declared} base)</span></td>
              <td>{baseToWhole(committedOf(partition).toString(), decimals)} {unitName} <span className="text-muted-foreground">({committedOf(partition).toString()} base)</span></td>
              <td>{baseToWhole(partition.available, decimals)} {unitName}</td></tr>)}</tbody></table>}
          <p className="text-sm">Total supply {baseToWhole(partitions.totalSupply, decimals)} {unitName}. Saving sets the on-ramp budget; it does not add to it.</p>
          <div className="grid gap-3 sm:grid-cols-2">
            <div><Label htmlFor="onramp-budget">On-ramp budget ({unitName}, whole tokens)</Label>
              <Input id="onramp-budget" inputMode="decimal" disabled={busy} value={budget} onChange={event => setBudget(event.target.value)} /></div>
            <div><Label htmlFor="onramp-budget-retype">Type the budget again to confirm</Label>
              <Input id="onramp-budget-retype" inputMode="decimal" disabled={busy} value={budgetRetyped} onChange={event => setBudgetRetyped(event.target.value)} /></div>
          </div>
          {budgetBase?.ok && <p className="text-sm">{budget.trim()} {unitName} = {budgetBase.value} base units.</p>}
          {budgetHint && <p className="text-sm text-destructive">{budgetHint}</p>}
          {budgetBase?.ok && !budgetHint && budgetRetyped && budgetRetyped.trim() !== budget.trim() && <p className="text-sm text-destructive">The two entries differ.</p>}
          <Button disabled={busy || !budgetReady} onClick={() => void run(saveBudget)}>Set on-ramp budget</Button>
        </>}
      </section>

      <section className="space-y-3 rounded border p-4" aria-label="Price">
        <h2 className="font-semibold">Price</h2>
        {sectionErrors.price && <p role="alert" className="text-destructive">{sectionErrors.price}</p>}
        {!sectionErrors.price && !price && <p>No price is registered; card payments cannot be credited.</p>}
        {price && <p>Version {price.version} ({price.status}): {price.unitsPerMinorUnit} base units per cent, so $1 buys {rateToTokensPerDollar(price.unitsPerMinorUnit, decimals)} {unitName}.
          {' '}{price.status === 'Retired' ? 'Retired: nothing is sold.'
            : daysLeft !== null && daysLeft > 0 ? `${daysLeft} of ${PRICE_MAX_AGE_DAYS} days left before it goes stale.` : 'Stale: the node refuses to price with it. Register it again.'}
          {' '}Source {price.source}, declared {new Date(price.declaredAt).toLocaleDateString('en-US')}.</p>}
        <div className="grid gap-3 sm:grid-cols-2">
          <div><Label htmlFor="onramp-price">Price (USD per {unitName || 'token'})</Label>
            <Input id="onramp-price" inputMode="decimal" disabled={busy} value={usdPerToken} onChange={event => setUsdPerToken(event.target.value)} /></div>
          <div><Label htmlFor="onramp-source">Source of this price</Label>
            <Input id="onramp-source" maxLength={SOURCE_MAX_LENGTH} disabled={busy} value={source} onChange={event => setSource(event.target.value)} /></div>
          <div className="sm:col-span-2"><Label htmlFor="onramp-note">Note (optional)</Label>
            <Input id="onramp-note" maxLength={NOTE_MAX_LENGTH} disabled={busy} value={note} onChange={event => setNote(event.target.value)} /></div>
        </div>
        {priceConversion && !priceConversion.ok && <p className="text-sm text-destructive">{priceConversion.hint}</p>}
        {priceConversion?.ok && <p className="text-sm">${usdPerToken.trim()} per {unitName} = {priceConversion.value.unitsPerMinorUnit}{!priceConversion.value.exact && ' (rounded down)'} base units per cent.
          {' '}$1 buys {priceConversion.value.tokensPerDollar} {unitName}.
          {price ? ` Replaces version ${price.version}.` : ' This is the first price.'}</p>}
        <Button disabled={busy || !priceReady} onClick={() => void run(savePrice)}>Register price</Button>
        {sectionErrors.versions && <p role="alert" className="text-destructive">{sectionErrors.versions}</p>}
        {loaded.versions.length > 0 && <table className="w-full text-left text-sm">
          <thead><tr><th>Version</th><th>Base units per cent</th><th>Status</th><th>Declared</th><th>Source</th></tr></thead>
          <tbody>{loaded.versions.map(version => <tr key={version.version}><td>{version.version}</td><td>{version.unitsPerMinorUnit}</td><td>{version.status}</td>
            <td>{new Date(version.declaredAt).toLocaleDateString('en-US')}</td><td>{version.source}</td></tr>)}</tbody></table>}
      </section>
    </>}
  </main>
}
