"use client"

import { useEffect, useRef, useState } from 'react'
import type { FungibleCreationView, PlatformGenesisRequest, PlatformGenesisResponse, PlatformTokenState } from 'azoa-sdk'
import Link from 'next/link'
import { OperatorRequestError, operatorRequest } from '@/lib/operator-client'
import { Button } from '@/components/ui/button'
import { Input } from '@/components/ui/input'
import { Label } from '@/components/ui/label'
import { isFungibleCommandSuperseded } from '@/lib/fungible-command-recovery'

type SavedCommand = { id: string; kind: 'continue' | 'replace' | 'accept-quote'; body: { requestId?: string; version: number; quoteId?: string } }
type Journal = { definition?: PlatformGenesisRequest; operationId?: string; command?: SavedCommand }

const OPERATION_ID = /^(?:[0-9a-f]{32}|[0-9a-f]{64})$/i
const REQUEST_ID = /^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$/i
const QUOTE_ID = /^[0-9a-f]{64}$/
/** Ceilings (native base units) sent with the one-click path and enforced by the node. */
const MAX_NETWORK_FEE_BASE_UNITS = '10000'
const MAX_MINIMUM_BALANCE_BASE_UNITS = '100000'
const SIGN_IN_AGAIN_CODES = ['STALE_OPERATOR_SESSION', 'RECENT_OPERATOR_LOGIN_REQUIRED']
const NETWORKS = ['Devnet', 'Testnet', 'Mainnet']
const DISCARD_REASON_MIN_LENGTH = 20
const DISCARD_REASON_MAX_LENGTH = 500
const DISCARDABLE_STATES = ['AwaitingConsent', 'Admitted', 'FailedNoEffect']
/** Code defaults for the claim form; the owner-chosen total and the network are always typed, never defaulted. */
const DEFAULT_DRAFT = { chainType: 'Algorand', name: 'Arda', unitName: 'ARDA', total: '', decimals: '2', expectedNetwork: '' }
const COMMAND_KINDS: readonly SavedCommand['kind'][] = ['continue', 'replace', 'accept-quote']

/** Base units as whole units, e.g. 1000000000000000 at 2 decimals is 10,000,000,000,000. */
function toWholeUnits(baseUnits: string, decimals: number): string {
  if (!/^\d+$/.test(baseUnits) || !Number.isSafeInteger(decimals) || decimals < 0) return baseUnits
  const scale = 10n ** BigInt(decimals)
  const value = BigInt(baseUnits)
  const whole = (value / scale).toLocaleString('en-US')
  const fraction = (value % scale).toString().padStart(decimals, '0').replace(/0+$/, '')
  return fraction ? `${whole}.${fraction}` : whole
}

/** Resume state lives in the page URL (no browser storage on operator pages): the operation and any unacknowledged command. */
function readJournalFromUrl(search: string): Journal {
  const params = new URLSearchParams(search)
  const operationId = params.get('operation') ?? ''
  if (!OPERATION_ID.test(operationId)) return {}
  const kind = params.get('command') as SavedCommand['kind'] | null
  const version = Number(params.get('version'))
  const requestId = params.get('request') ?? ''
  const quoteId = params.get('quote') ?? ''
  if (!kind || !COMMAND_KINDS.includes(kind) || !params.has('version') || !Number.isSafeInteger(version) || version < 0) return { operationId }
  if (kind === 'accept-quote') return QUOTE_ID.test(quoteId) ? { operationId, command: { id: operationId, kind, body: { version, quoteId } } } : { operationId }
  return REQUEST_ID.test(requestId) ? { operationId, command: { id: operationId, kind, body: { version, requestId } } } : { operationId }
}

function writeJournalToUrl(journal: Journal) {
  const url = new URL(window.location.href)
  for (const key of ['operation', 'command', 'version', 'request', 'quote']) url.searchParams.delete(key)
  const operationId = journal.command?.id ?? journal.operationId
  if (operationId) url.searchParams.set('operation', operationId)
  if (journal.command) {
    url.searchParams.set('command', journal.command.kind)
    url.searchParams.set('version', String(journal.command.body.version))
    if (journal.command.body.requestId) url.searchParams.set('request', journal.command.body.requestId)
    if (journal.command.body.quoteId) url.searchParams.set('quote', journal.command.body.quoteId)
  }
  window.history.replaceState(window.history.state, '', url)
}

export default function PlatformGenesisPage() {
  const journal = useRef<Journal>({})
  const alive = useRef(true)
  const lock = useRef(false)
  const [ready, setReady] = useState(false)
  const [busy, setBusy] = useState(false)
  const [error, setError] = useState<string | null>(null)
  const [signInAgain, setSignInAgain] = useState(false)
  const [now, setNow] = useState(() => Date.now())
  const [saved, setSaved] = useState<Journal>({})
  const [state, setState] = useState<PlatformTokenState | null>(null)
  const [operation, setOperation] = useState<FungibleCreationView | null>(null)
  const [draft, setDraft] = useState(DEFAULT_DRAFT)
  const [totalRetyped, setTotalRetyped] = useState('')
  const [confirmed, setConfirmed] = useState(false)
  const [discardReason, setDiscardReason] = useState('')
  const [discardConfirmed, setDiscardConfirmed] = useState(false)
  const [lookup, setLookup] = useState('')
  const [feeConsent, setFeeConsent] = useState(false)

  function persist(next: Journal) {
    writeJournalToUrl(next)
    journal.current = next
    if (alive.current) setSaved(next)
  }

  async function run(work: () => Promise<void>) {
    if (lock.current || !ready) return
    lock.current = true; setBusy(true); setError(null); setSignInAgain(false)
    try { await work() }
    catch (failure) {
      if (!alive.current) return
      const code = failure instanceof OperatorRequestError ? failure.code : undefined
      if (code && SIGN_IN_AGAIN_CODES.includes(code)) { setSignInAgain(true); setError('Sign in again, then retry.') }
      else setError(failure instanceof Error ? failure.message : 'The original request remains saved. Sign in again if required, then replay it.')
    }
    finally { lock.current = false; if (alive.current) setBusy(false) }
  }

  useEffect(() => {
    alive.current = true
    journal.current = readJournalFromUrl(window.location.search)
    setSaved(journal.current)
    setLookup(journal.current.operationId ?? '')
    setReady(true)
    return () => { alive.current = false }
  }, [])

  const quoteExpiry = operation?.quote ? Date.parse(operation.quote.expiresAt) : Number.NaN
  useEffect(() => {
    if (!Number.isFinite(quoteExpiry)) return
    const timer = setInterval(() => setNow(Date.now()), 1000)
    return () => clearInterval(timer)
  }, [quoteExpiry])

  /** Adopts server state; a saved accept-quote command the server has already moved past can never win its CAS, so it is dropped rather than left to block the console. */
  function adopt(view: FungibleCreationView) {
    const pending = journal.current.command
    if (pending?.kind === 'accept-quote' && pending.id === view.operationId && (view.version > pending.body.version || view.state !== 'AwaitingConsent'))
      persist({ ...journal.current, command: undefined })
    setOperation(view)
  }

  const draftDecimals = Number(draft.decimals)
  const draftValid = /^[1-9]\d*$/.test(draft.total) && NETWORKS.includes(draft.expectedNetwork)
    && Number.isSafeInteger(draftDecimals) && draftDecimals >= 0 && totalRetyped === draft.total

  async function admit() {
    const request = journal.current.definition ?? { ...draft, decimals: Number(draft.decimals), confirmIrreversible: true as const }
    if (!journal.current.definition && !confirmed) throw new Error('Confirm the immutable definition first.')
    persist({ ...journal.current, definition: request })
    const result = await operatorRequest<PlatformGenesisResponse>('platform-token/genesis', { method: 'POST', body: request })
    if (!alive.current) return
    if (result.operation) {
      persist({ ...journal.current, operationId: result.operation.operationId })
      setOperation(result.operation); setLookup(result.operation.operationId)
    } else if (result.state === 'Completed') {
      const verified = await operatorRequest<PlatformTokenState>('platform-token')
      if (alive.current) setState(verified)
    } else throw new Error('The node returned no durable genesis operation; replay the original definition.')
  }

  /** Retires an unsent claim server-side, then clears the URL journal and resets the form so a corrected definition can be claimed. */
  async function discard() {
    if (!operation || !discardConfirmed || discardReason.trim().length < DISCARD_REASON_MIN_LENGTH) return
    await operatorRequest<FungibleCreationView>(`platform-token/creation/${operation.operationId}/discard`,
      { method: 'POST', body: { version: operation.version, reason: discardReason.trim(), confirmDiscard: true } })
    if (!alive.current) return
    persist({})
    setDraft({ ...DEFAULT_DRAFT, expectedNetwork: operation.network })
    setTotalRetyped(''); setConfirmed(false); setDiscardReason(''); setDiscardConfirmed(false)
    setOperation(null); setLookup(''); setFeeConsent(false)
  }

  async function observe(id = operation?.operationId ?? lookup) {
    if (!OPERATION_ID.test(id)) throw new Error('Enter the original operation ID.')
    const result = await operatorRequest<FungibleCreationView>(`platform-token/creation/${id}/refresh`, { method: 'POST', body: {} })
    if (!alive.current) return
    adopt(result); persist({ ...journal.current, operationId: result.operationId })
  }

  async function quote() {
    if (!operation) return
    const result = await operatorRequest<FungibleCreationView>(`platform-token/creation/${operation.operationId}/quote`, { method: 'POST', body: {} })
    if (alive.current) {
      adopt(result)
    }
  }

  /** One click, one server call: fresh operator authority, fresh quote and acceptance within the caps and expected payer. Never continues (signing). */
  async function freshQuoteAndAccept() {
    if (!operation || !feeConsent) return
    // The atomic call supersedes any saved accept-quote: that command can only replay a quote the stale authority could never accept.
    if (journal.current.command?.kind === 'accept-quote') persist({ ...journal.current, command: undefined })
    const body = { version: operation.version, requestId: crypto.randomUUID(), maxNetworkFeeBaseUnits: MAX_NETWORK_FEE_BASE_UNITS,
      maxMinimumBalanceBaseUnits: MAX_MINIMUM_BALANCE_BASE_UNITS, expectedPayerAddress: operation.walletAddress }
    try {
      const accepted = await operatorRequest<FungibleCreationView>(`platform-token/creation/${operation.operationId}/authorize-and-accept`, { method: 'POST', body })
      if (alive.current) adopt(accepted)
    } catch (failure) {
      if (failure instanceof OperatorRequestError && failure.code === 'VERSION_CHANGED') await observe(operation.operationId)
      throw failure
    }
  }

  async function command(kind: SavedCommand['kind']) {
    if (!operation) return
    const prior = journal.current.command
    if (prior && (prior.id !== operation.operationId || prior.kind !== kind)) throw new Error('Replay the saved command before authorizing another step.')
    const request = prior ?? { id: operation.operationId, kind, body: kind === 'accept-quote'
      ? { version: operation.version, quoteId: operation.quote?.quoteId }
      : { version: operation.version, requestId: crypto.randomUUID() } }
    if (kind === 'accept-quote' && !request.body.quoteId) throw new Error('Load the exact quote before accepting costs.')
    persist({ ...journal.current, command: request })
    const result = await operatorRequest<FungibleCreationView>(`platform-token/creation/${request.id}/${request.kind}`, { method: 'POST', body: request.body })
    if (!alive.current) return
    persist({ ...journal.current, command: undefined }); adopt(result)
  }

  async function reconcileCommand() {
    const pending = journal.current.command
    if (!pending) return
    const observed = await operatorRequest<FungibleCreationView>(`platform-token/creation/${pending.id}`)
    if (!alive.current) return
    setOperation(observed)
    if (!isFungibleCommandSuperseded({ operationId: pending.id, version: pending.body.version }, observed))
      throw new Error('The server has not fenced this saved version. Preserve and replay the original command.')
    persist({ ...journal.current, command: undefined })
  }

  return <main className="space-y-5">
    <h1 className="text-2xl font-semibold">Platform genesis</h1>
    <p>One immutable definition is allowed per network. Admission does not sign. Costs require separate consent, and platform activation follows confirmed issuance and reserve accounting.</p>
    <p>Saved-command reconciliation requires a later server revision. It does not withdraw an authorization that already committed.</p>
    <p className="text-sm text-muted-foreground">Resume state (the operation and any unacknowledged command) is kept in this page&apos;s address, never in browser storage. Keep this tab or copy its URL before navigating away.</p>
    <Button variant="outline" disabled={busy || !ready} onClick={() => void run(async () => { const value = await operatorRequest<PlatformTokenState>('platform-token'); if (alive.current) setState(value) })}>Read verified platform supply</Button>
    {state && <div className="rounded border p-3"><p>Verified asset {state.definition.assetId} - {state.definition.chainType} / {state.definition.network}</p><p>Total {state.supply.total}; circulating {state.supply.circulating}; in reserve {state.supply.inReserve} atomic units.</p></div>}
    <section className="space-y-3 rounded border p-4">
      <h2 className="font-semibold">Freeze or replay the original definition</h2>
      <div className="grid gap-3 sm:grid-cols-2">{(['chainType', 'name', 'unitName', 'total', 'decimals', 'expectedNetwork'] as const).map(field => <div key={field}>
        <Label htmlFor={`genesis-${field}`}>{field === 'total' ? 'Total atomic units (exact integer)' : field}</Label>
        <Input id={`genesis-${field}`} required={field === 'total' || field === 'expectedNetwork'} disabled={!!saved.definition || busy} value={saved.definition ? String(saved.definition[field]) : draft[field]}
          onChange={event => setDraft(current => ({ ...current, [field]: event.target.value }))} />
      </div>)}</div>
      {!saved.definition && <div><Label htmlFor="genesis-total-retype">Type the total again to confirm</Label>
        <Input id="genesis-total-retype" disabled={busy} value={totalRetyped} onChange={event => setTotalRetyped(event.target.value)} />
        {/^[1-9]\d*$/.test(draft.total) && Number.isSafeInteger(draftDecimals) && draftDecimals >= 0 && <p className="text-sm">{draft.total} base units = {toWholeUnits(draft.total, draftDecimals)} {draft.unitName} on {draft.expectedNetwork || 'no network selected'}.</p>}</div>}
      {!saved.definition && <label className="flex min-h-11 items-center gap-2"><input type="checkbox" checked={confirmed} onChange={event => setConfirmed(event.target.checked)} />I understand supply, decimals, name and network cannot be changed after this definition is claimed.</label>}
      <Button disabled={busy || !ready || (!saved.definition && (!confirmed || !draftValid))} onClick={() => void run(admit)}>{saved.definition ? 'Replay original genesis definition' : 'Claim definition and inspect costs'}</Button>
    </section>
    {error && <p role="alert" className="text-destructive">{error}{signInAgain && <> <Link className="underline" href="/operator/login">Sign in</Link></>}</p>}
    <div className="flex flex-wrap gap-2"><Input aria-label="Original genesis operation ID" value={lookup} onChange={event => setLookup(event.target.value)} />
      <Button variant="outline" disabled={busy || !lookup || !ready} onClick={() => void run(() => observe(lookup))}>Recover original operation</Button></div>
    {operation && <section className="space-y-3 rounded border p-4">
      <h2 className="font-semibold">{operation.state} - {operation.chainType} / {operation.network}</h2>
      <p className="break-all">Operation {operation.operationId} - revision {operation.version}</p>
      <p className="break-all">Reserve: {operation.walletAddress}</p>
      {operation.definition && <section className="rounded border p-3" aria-label="Frozen definition">
        <p className="font-medium">Frozen definition</p>
        <p>{operation.definition.name} ({operation.definition.unitName}) on {operation.chainType} / {operation.network}</p>
        <p>Total {operation.definition.totalBaseUnits} base units = {toWholeUnits(operation.definition.totalBaseUnits, operation.definition.decimals)} {operation.definition.unitName} at {operation.definition.decimals} decimals.</p></section>}
      {operation.assetId && <p>Finalized asset {operation.assetId}</p>}
      {operation.transactionId && <p className="break-all">Transaction {operation.transactionId}</p>}
      {operation.detail && <p>{operation.detail}</p>}
      {operation.quote && <div className="rounded bg-muted p-3"><p>Network fee: {operation.quote.networkFeeBaseUnits} atomic {operation.quote.currency}; minimum balance locked: {operation.quote.minimumBalanceBaseUnits} atomic units (currency decimals {operation.quote.decimals}).</p>
        <p className="break-all">Payer {operation.quote.payerAddress}</p><p>Quote expires {operation.quote.expiresAt}{Number.isFinite(quoteExpiry) && <> - {quoteExpiry > now ? `${formatCountdown(quoteExpiry - now)} left` : 'expired, request a fresh quote'}</>}</p></div>}
      <div className="flex flex-wrap gap-2">
        <Button variant="outline" disabled={busy} onClick={() => void run(() => observe())}>Observe authorized wire</Button>
        {saved.command ? <><Button disabled={busy} onClick={() => void run(() => command(saved.command!.kind))}>Replay saved {saved.command.kind}</Button>
          <Button variant="outline" disabled={busy} onClick={() => void run(reconcileCommand)}>Reconcile saved command with server</Button>
          {saved.command.kind === 'accept-quote' && operation.state === 'AwaitingConsent' && <Button variant="outline" disabled={busy} onClick={() => void run(quote)}>Replace unaccepted quote</Button>}</> : <>
          {operation.state === 'AwaitingConsent' && <>
            <Button variant="outline" disabled={busy} onClick={() => void run(() => command('continue'))}>Renew this operation&apos;s operator authority</Button>
            <Button variant="outline" disabled={busy} onClick={() => void run(quote)}>Request cost quote</Button>
            {operation.quote && <Button disabled={busy} onClick={() => void run(() => command('accept-quote'))}>Accept exact displayed costs</Button>}
          </>}
          {['Admitted', 'Preparing', 'Prepared'].includes(operation.state) && <Button disabled={busy} onClick={() => void run(() => command('continue'))}>Authorize and continue genesis</Button>}
          {operation.state === 'FailedNoEffect' && <Button disabled={busy} onClick={() => void run(() => command('replace'))}>Authorize replacement with a new quote</Button>}
        </>}
        {operation.state === 'AwaitingConsent' && (!saved.command || saved.command.kind === 'accept-quote') && <>
          <label className="flex min-h-11 items-center gap-2"><input type="checkbox" checked={feeConsent} onChange={event => setFeeConsent(event.target.checked)} />I accept a network fee up to {MAX_NETWORK_FEE_BASE_UNITS} and a minimum balance up to {MAX_MINIMUM_BALANCE_BASE_UNITS} (native base units)</label>
          <Button disabled={busy || !feeConsent} onClick={() => void run(freshQuoteAndAccept)}>Get fresh quote and accept</Button>
        </>}
      </div>
      {operation.purpose === 'PlatformGenesis' && DISCARDABLE_STATES.includes(operation.state) && <div className="space-y-2 rounded border border-destructive/40 p-3">
        <Label htmlFor="genesis-discard-reason">Reason for discarding this claim</Label>
        <Input id="genesis-discard-reason" maxLength={DISCARD_REASON_MAX_LENGTH} disabled={busy} value={discardReason} onChange={event => setDiscardReason(event.target.value)} />
        <label className="flex min-h-11 items-center gap-2"><input type="checkbox" checked={discardConfirmed} onChange={event => setDiscardConfirmed(event.target.checked)} />Nothing was sent to the chain; discard this claim so a corrected definition can be claimed.</label>
        <Button variant="outline" disabled={busy || !discardConfirmed || discardReason.trim().length < DISCARD_REASON_MIN_LENGTH} onClick={() => void run(discard)}>Discard this unsent claim</Button>
      </div>}
      <p className="text-sm">To pause, withhold continuation. There is no permanent genesis cancellation: already-authorized bytes may still settle. Observing does not request new signatures or faucet funding. Fund the original reserve&apos;s displayed fees and minimum balance explicitly.</p>
    </section>}
  </main>
}

function formatCountdown(milliseconds: number) {
  const seconds = Math.ceil(milliseconds / 1000)
  return `${Math.floor(seconds / 60)}:${String(seconds % 60).padStart(2, '0')}`
}
