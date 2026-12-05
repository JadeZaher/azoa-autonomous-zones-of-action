'use client'

// System custodial wallets: platform-held keys operators create and manage. Holding only — no signing here.
import { useState } from 'react'
import { Button } from '@/components/ui/button'
import { Input } from '@/components/ui/input'
import { Label } from '@/components/ui/label'
import { CardContent, CardHeader, CardTitle } from '@/components/ui/card'
import { Table, TableBody, TableCell, TableHead, TableHeader, TableRow } from '@/components/ui/table'
import { FlatCard, OperatorError, OperatorLoading, OperatorPageHeader, StatusPill, formatOperatorDate } from '@/components/operator/operator-ui'
import type { CustodyStatusView, SystemCustodialWallet, SystemCustodialWalletList } from '@/lib/operator-contracts'
import { useOperatorMutation, useOperatorResource } from '@/lib/use-operator-resource'

const CHAINS = ['Algorand', 'Solana', 'Ethereum'] as const
type Filter = 'active' | 'archived'
type RowAction = { kind: 'rename' | 'transfer' | 'archive'; wallet: SystemCustodialWallet }

const selectClass = 'h-11 w-full border border-input bg-background px-3 text-sm'

export default function OperatorCustodyPage() {
  const status = useOperatorResource<CustodyStatusView>('custody/status', 'Custody status could not be read.')
  const [filter, setFilter] = useState<Filter>('active')
  const list = useOperatorResource<SystemCustodialWalletList>(`custody/wallets?status=${filter}`, 'System wallets could not be read.')
  const mutation = useOperatorMutation()
  const [chain, setChain] = useState<string>(CHAINS[0])
  const [label, setLabel] = useState('')
  const [purpose, setPurpose] = useState('')
  const [action, setAction] = useState<RowAction | null>(null)
  const [actionValue, setActionValue] = useState('')
  const [notice, setNotice] = useState<string | null>(null)
  const [copied, setCopied] = useState<string | null>(null)

  const available = status.data?.available === true
  const unavailableReason = status.data && !status.data.available
    ? status.data.reason ?? 'This node cannot hold signing keys right now.'
    : null

  async function create() {
    setNotice(null)
    const body = purpose.trim() ? { chain, label: label.trim(), purpose: purpose.trim() } : { chain, label: label.trim() }
    const wallet = await mutation.run<SystemCustodialWallet>('custody/wallets', 'POST', body)
    if (!wallet) return
    setLabel('')
    setPurpose('')
    setNotice(`Created ${wallet.label} on ${wallet.chain} at ${wallet.address}.`)
    await list.reload()
  }

  function begin(next: RowAction) {
    setNotice(null)
    setAction(next)
    setActionValue(next.kind === 'rename' ? next.wallet.label : '')
  }

  async function confirm() {
    if (!action) return
    const id = action.wallet.id
    const result = action.kind === 'rename'
      ? await mutation.run<SystemCustodialWallet>(`custody/wallets/${id}/relabel`, 'POST', { label: actionValue.trim() })
      : action.kind === 'transfer'
        ? await mutation.run<SystemCustodialWallet>(`custody/wallets/${id}/transfer-custodian`, 'POST', { toAdminId: actionValue.trim() })
        : await mutation.run<{ id: string; status: string }>(`custody/wallets/${id}/archive`, 'POST', {})
    if (!result) return
    setNotice(action.kind === 'rename' ? `Renamed to ${actionValue.trim()}.`
      : action.kind === 'transfer' ? `Custody of ${action.wallet.label} moved to ${actionValue.trim()}.`
        : `${action.wallet.label} is archived. Its key is kept; nothing was moved.`)
    setAction(null)
    await list.reload()
  }

  async function copy(address: string) {
    if (typeof navigator === 'undefined' || !navigator.clipboard?.writeText) return
    await navigator.clipboard.writeText(address)
    setCopied(address)
  }

  const actionReady = action?.kind === 'archive'
    || (action?.kind === 'rename' && actionValue.trim().length > 0 && actionValue.trim().length <= 80)
    || (action?.kind === 'transfer' && /^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$/i.test(actionValue.trim()))

  return (
    <div className="flex flex-col gap-8">
      <OperatorPageHeader eyebrow="Custody" title="System wallets"
        description="Wallets the platform holds. Spending stays on the treasury paths."
        onRefresh={() => { void status.reload(); void list.reload() }} refreshing={status.loading || list.loading} />
      {(status.error || list.error || mutation.error) && (
        <OperatorError message={(mutation.error ?? status.error ?? list.error)!} onRetry={() => { void status.reload(); void list.reload() }} />
      )}
      {notice && <p role="status" className="text-sm">{notice}</p>}

      <FlatCard>
        <CardHeader>
          <CardTitle className="flex flex-wrap items-center gap-2">
            Custody
            {status.data && <StatusPill tone={available ? 'ready' : 'attention'}>{status.data.custodyMode}</StatusPill>}
          </CardTitle>
        </CardHeader>
        <CardContent>
          <form className="grid gap-3 sm:grid-cols-[10rem_1fr_1fr_auto] sm:items-end"
            onSubmit={event => { event.preventDefault(); void create() }}>
            <div className="space-y-1">
              <Label htmlFor="custody-chain">Chain</Label>
              <select id="custody-chain" className={selectClass} value={chain} onChange={event => setChain(event.target.value)}>
                {CHAINS.map(item => <option key={item} value={item}>{item}</option>)}
              </select>
            </div>
            <div className="space-y-1">
              <Label htmlFor="custody-label">Label</Label>
              <Input id="custody-label" className="h-11" value={label} maxLength={80} onChange={event => setLabel(event.target.value)} />
            </div>
            <div className="space-y-1">
              <Label htmlFor="custody-purpose">Purpose (optional)</Label>
              <Input id="custody-purpose" className="h-11" value={purpose} maxLength={280} onChange={event => setPurpose(event.target.value)} />
            </div>
            <Button type="submit" className="min-h-11 rounded-none" aria-describedby={unavailableReason ? 'custody-unavailable' : undefined}
              disabled={!available || mutation.busy || label.trim().length === 0}>Create wallet</Button>
          </form>
          {unavailableReason && <p id="custody-unavailable" className="mt-3 text-sm text-muted-foreground">{unavailableReason}</p>}
        </CardContent>
      </FlatCard>

      <FlatCard>
        <CardHeader className="flex flex-row items-center justify-between gap-2">
          <CardTitle>Wallets</CardTitle>
          <div role="group" aria-label="Wallet status" className="flex">
            {(['active', 'archived'] as const).map(item => (
              <Button key={item} variant={filter === item ? 'default' : 'outline'} size="sm" className="min-h-11 rounded-none capitalize"
                aria-pressed={filter === item} onClick={() => { setAction(null); setFilter(item) }}>{item}</Button>
            ))}
          </div>
        </CardHeader>
        <CardContent className="space-y-4">
          {list.loading && !list.data ? <OperatorLoading label="Reading system wallets" /> : list.data && list.data.items.length === 0 ? (
            <p className="text-sm text-muted-foreground">No {filter} system wallets.</p>
          ) : list.data && (
            <Table>
              <TableHeader>
                <TableRow>
                  <TableHead>Label</TableHead>
                  <TableHead>Chain</TableHead>
                  <TableHead>Address</TableHead>
                  <TableHead>Custodian</TableHead>
                  <TableHead>Created</TableHead>
                  {filter === 'active' && <TableHead><span className="sr-only">Actions</span></TableHead>}
                </TableRow>
              </TableHeader>
              <TableBody>
                {list.data.items.map(wallet => (
                  <TableRow key={wallet.id}>
                    <TableCell>
                      <span className="font-medium">{wallet.label}</span>
                      {wallet.purpose && <span className="block text-xs text-muted-foreground">{wallet.purpose}</span>}
                    </TableCell>
                    <TableCell>{wallet.chain}</TableCell>
                    <TableCell>
                      <span className="flex items-center gap-2">
                        <code className="max-w-[16rem] truncate font-mono text-xs" title={wallet.address}>{wallet.address}</code>
                        <Button variant="ghost" size="sm" className="min-h-11 rounded-none" aria-label={`Copy address of ${wallet.label}`}
                          onClick={() => void copy(wallet.address)}>{copied === wallet.address ? 'Copied' : 'Copy'}</Button>
                      </span>
                    </TableCell>
                    <TableCell className="font-mono text-xs">{wallet.custodianAdminId}</TableCell>
                    <TableCell className="text-xs">{formatOperatorDate(wallet.createdAt)}</TableCell>
                    {filter === 'active' && (
                      <TableCell>
                        <span className="flex gap-1">
                          <Button variant="outline" size="sm" className="min-h-11 rounded-none" onClick={() => begin({ kind: 'rename', wallet })}>Rename</Button>
                          <Button variant="outline" size="sm" className="min-h-11 rounded-none" onClick={() => begin({ kind: 'transfer', wallet })}>Transfer</Button>
                          <Button variant="outline" size="sm" className="min-h-11 rounded-none" onClick={() => begin({ kind: 'archive', wallet })}>Archive</Button>
                        </span>
                      </TableCell>
                    )}
                  </TableRow>
                ))}
              </TableBody>
            </Table>
          )}

          {action && (
            <form className="space-y-2 border border-border p-3" onSubmit={event => { event.preventDefault(); void confirm() }}>
              {action.kind === 'archive' ? (
                <p className="text-sm">Archive {action.wallet.label}? It leaves the active list; its key is kept and nothing is moved.</p>
              ) : (
                <>
                  <Label htmlFor="custody-action-value">
                    {action.kind === 'rename' ? `New label for ${action.wallet.label}` : `Admin id of the new custodian of ${action.wallet.label}`}
                  </Label>
                  <Input id="custody-action-value" className="h-11" value={actionValue} maxLength={action.kind === 'rename' ? 80 : 36}
                    onChange={event => setActionValue(event.target.value)} />
                </>
              )}
              <div className="flex gap-2">
                <Button type="submit" className="min-h-11 rounded-none" disabled={mutation.busy || !actionReady}>
                  {action.kind === 'rename' ? 'Rename' : action.kind === 'transfer' ? 'Transfer custody' : 'Archive wallet'}
                </Button>
                <Button type="button" variant="outline" className="min-h-11 rounded-none" onClick={() => setAction(null)}>Cancel</Button>
              </div>
            </form>
          )}
        </CardContent>
      </FlatCard>
    </div>
  )
}
