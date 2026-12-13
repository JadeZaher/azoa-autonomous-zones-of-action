"use client"

import { useEffect, useRef, useState } from 'react'
import type { FungibleCreationView, PlatformGenesisRequest, PlatformGenesisResponse, PlatformTokenState } from 'azoa-sdk'
import Link from 'next/link'
import { OperatorRequestError, operatorRequest } from '@/lib/operator-client'
import { Button } from '@/components/ui/button'
import { Input } from '@/components/ui/input'
import { Label } from '@/components/ui/label'
import { isFungibleCommandSuperseded } from '@/lib/fungible-command-recovery'

type SavedCommand = { id: string; kind: 'confirm' | 'replace'; body: { requestId: string; version: number } }
/** Provider dry run of the frozen genesis (GET .../preview); base-unit strings, validity as chain positions. */
type GenesisPreview = { wouldSucceed: boolean; failureMessage?: string | null; networkFeeBaseUnits: string; reservedBalanceBaseUnits: string;
  nativeCurrency: string; nativeDecimals: number; validFromPosition: string; validUntilPosition: string; approximateValidUntilUtc?: string | null;
  asset: { name: string; unitName: string; totalBaseUnits: string; decimals: number; replayKeyHex?: string | null } }
type Journal = { definition?: PlatformGenesisRequest; operationId?: string; command?: SavedCommand }

const OPERATION_ID = /^(?:[0-9a-f]{32}|[0-9a-f]{64})$/i
const REQUEST_ID = /^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$/i
const SIGN_IN_AGAIN_CODES = ['STALE_OPERATOR_SESSION', 'RECENT_OPERATOR_LOGIN_REQUIRED']
const NETWORKS = ['Devnet', 'Testnet', 'Mainnet']
const DISCARD_REASON_MIN_LENGTH = 20
const DISCARD_REASON_MAX_LENGTH = 500
const DISCARDABLE_STATES = ['AwaitingConsent', 'Admitted', 'FailedNoEffect']
/** Code defaults for the claim form; the owner-chosen total and the network are always typed, never defaulted. */
const DEFAULT_DRAFT = { chainType: 'Algorand', name: 'Arda', unitName: 'ARDA', total: '', decimals: '2', expectedNetwork: '' }
const COMMAND_KINDS: readonly SavedCommand['kind'][] = ['confirm', 'replace']
/** States the single confirm drives or resumes (same request id) to completion. */
const CONFIRMABLE_STATES = ['AwaitingConsent', 'Admitted', 'Preparing', 'Prepared', 'Submitted', 'NeedsOperator']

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
  if (!kind || !COMMAND_KINDS.includes(kind) || !params.has('version') || !Number.isSafeInteger(version) || version < 0) return { operationId }
  return REQUEST_ID.test(requestId) ? { operationId, command: { id: operationId, kind, body: { version, requestId } } } : { operationId }
}

function writeJournalToUrl(journal: Journal) {
  const url = new URL(window.location.href)
  for (const key of ['operation', 'command', 'version', 'request']) url.searchParams.delete(key)
  const operationId = journal.command?.id ?? journal.operationId
  if (operationId) url.searchParams.set('operation', operationId)
  if (journal.command) {
    url.searchParams.set('command', journal.command.kind)
    url.searchParams.set('version', String(journal.command.body.version))
    url.searchParams.set('request', journal.command.body.requestId)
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
  const [saved, setSaved] = useState<Journal>({})
  const [state, setState] = useState<PlatformTokenState | null>(null)
  const [operation, setOperation] = useState<FungibleCreationView | null>(null)
  const [draft, setDraft] = useState(DEFAULT_DRAFT)
  const [totalRetyped, setTotalRetyped] = useState('')
  const [confirmed, setConfirmed] = useState(false)
  const [discardReason, setDiscardReason] = useState('')
  const [discardConfirmed, setDiscardConfirmed] = useState(false)
  const [lookup, setLookup] = useState('')
  const [loadedPreview, setLoadedPreview] = useState<{ operationId: string; value: GenesisPreview } | null>(null)
  const [createTotalRetyped, setCreateTotalRetyped] = useState('')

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

  /** Loads the provider dry run whenever an operation is awaiting its single consent. */
  const previewKey = operation?.state === 'AwaitingConsent' ? operation.operationId : null
  const preview = previewKey && loadedPreview?.operationId === previewKey ? loadedPreview.value : null
  useEffect(() => {
    if (!previewKey) return
    operatorRequest<GenesisPreview>(`platform-token/creation/${previewKey}/preview`)
      .then(value => { if (alive.current) setLoadedPreview({ operationId: previewKey, value }) })
      .catch(failure => { if (alive.current) setError(failure instanceof Error ? failure.message : 'The creation preview is unavailable.') })
  }, [previewKey])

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
    setOperation(null); setLookup(''); setCreateTotalRetyped('')
  }

  async function observe(id = operation?.operationId ?? lookup) {
    if (!OPERATION_ID.test(id)) throw new Error('Enter the original operation ID.')
    const result = await operatorRequest<FungibleCreationView>(`platform-token/creation/${id}/refresh`, { method: 'POST', body: {} })
    if (!alive.current) return
    setOperation(result); persist({ ...journal.current, operationId: result.operationId })
  }

  async function command(kind: SavedCommand['kind']) {
    if (!operation) return
    const prior = journal.current.command
    if (prior && (prior.id !== operation.operationId || prior.kind !== kind)) throw new Error('Replay the saved command before authorizing another step.')
    const request = prior ?? { id: operation.operationId, kind, body: { version: operation.version, requestId: crypto.randomUUID() } }
    if (!prior && kind === 'confirm' && operation.definition && createTotalRetyped !== operation.definition.totalBaseUnits)
      throw new Error('Type the frozen total exactly to create the token.')
    persist({ ...journal.current, command: request })
    const body = kind === 'confirm' && operation.definition
      ? { ...request.body, confirmIrreversible: true, expectedTotalBaseUnits: operation.definition.totalBaseUnits, expectedNetwork: operation.network }
      : request.body
    const result = await operatorRequest<FungibleCreationView>(`platform-token/creation/${request.id}/${request.kind}`, { method: 'POST', body })
    if (!alive.current) return
    // A confirm that returns mid-flight stays saved so the same request id resumes it.
    if (kind !== 'confirm' || !CONFIRMABLE_STATES.includes(result.state)) persist({ ...journal.current, command: undefined })
    setOperation(result)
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
    <p>One immutable definition is allowed per network. Claiming does not sign. Creation is one irreversible step after a dry-run preview; the node verifies the issued asset against the definition.</p>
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
      {operation.state === 'AwaitingConsent' && preview && <section className="space-y-1 rounded bg-muted p-3" aria-label="Creation preview">
        <p className="font-medium">{preview.wouldSucceed ? 'Dry run succeeds' : `Dry run fails: ${preview.failureMessage ?? 'unknown reason'}`}</p>
        <p>{preview.asset.name} ({preview.asset.unitName}): {preview.asset.totalBaseUnits} base units at {preview.asset.decimals} decimals.</p>
        <p>Network fee {preview.networkFeeBaseUnits} and reserved balance {preview.reservedBalanceBaseUnits} atomic {preview.nativeCurrency} (currency decimals {preview.nativeDecimals}).</p>
        <p>Valid until position {preview.validUntilPosition}{preview.approximateValidUntilUtc && <> (about {preview.approximateValidUntilUtc})</>}.</p>
      </section>}
      <div className="flex flex-wrap items-end gap-2">
        <Button variant="outline" disabled={busy} onClick={() => void run(() => observe())}>Observe authorized wire</Button>
        {saved.command ? <><Button disabled={busy} onClick={() => void run(() => command(saved.command!.kind))}>Replay saved {saved.command.kind}</Button>
          <Button variant="outline" disabled={busy} onClick={() => void run(reconcileCommand)}>Reconcile saved command with server</Button></> : <>
          {CONFIRMABLE_STATES.includes(operation.state) && operation.definition && <>
            <div><Label htmlFor="genesis-create-total">Type the total to create the token</Label>
              <Input id="genesis-create-total" disabled={busy} value={createTotalRetyped} onChange={event => setCreateTotalRetyped(event.target.value)} /></div>
            <Button disabled={busy || createTotalRetyped !== operation.definition.totalBaseUnits || (operation.state === 'AwaitingConsent' && !preview?.wouldSucceed)}
              onClick={() => void run(() => command('confirm'))}>Create token (irreversible)</Button>
          </>}
          {operation.state === 'FailedNoEffect' && <Button disabled={busy} onClick={() => void run(() => command('replace'))}>Authorize replacement with a new quote</Button>}
        </>}
      </div>
      {operation.purpose === 'PlatformGenesis' && DISCARDABLE_STATES.includes(operation.state) && <div className="space-y-2 rounded border border-destructive/40 p-3">
        <Label htmlFor="genesis-discard-reason">Reason for discarding this claim</Label>
        <Input id="genesis-discard-reason" maxLength={DISCARD_REASON_MAX_LENGTH} disabled={busy} value={discardReason} onChange={event => setDiscardReason(event.target.value)} />
        <label className="flex min-h-11 items-center gap-2"><input type="checkbox" checked={discardConfirmed} onChange={event => setDiscardConfirmed(event.target.checked)} />Nothing was sent to the chain; discard this claim so a corrected definition can be claimed.</label>
        <Button variant="outline" disabled={busy || !discardConfirmed || discardReason.trim().length < DISCARD_REASON_MIN_LENGTH} onClick={() => void run(discard)}>Discard this unsent claim</Button>
      </div>}
      <p className="text-sm">Once created there is no cancellation: signed bytes may still settle, and a repeat confirm only resumes the same request. Observing does not request new signatures or faucet funding. Fund the original reserve&apos;s displayed fees and minimum balance explicitly.</p>
    </section>}
  </main>
}
