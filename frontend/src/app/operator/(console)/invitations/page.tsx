'use client'

// Platform invitations: create a one-time link, watch its status, revoke it. See `src/app/operator/AGENTS.md` §invitations.
import { useState } from 'react'
import { Copy, Plus } from 'lucide-react'
import { Button } from '@/components/ui/button'
import { Input } from '@/components/ui/input'
import { Label } from '@/components/ui/label'
import { CardContent, CardHeader, CardTitle } from '@/components/ui/card'
import { FlatCard, OperatorError, OperatorLoading, OperatorPageHeader, StatusPill, formatOperatorDate } from '@/components/operator/operator-ui'
import { useOperatorMutation, useOperatorResource } from '@/lib/use-operator-resource'
import type { InvitationKind, InvitationStatus, OperatorInvitation, OperatorInvitationCreated, OperatorInvitationList } from '@/lib/operator-contracts'

/** Built-in node-admin roles an invite may grant; node-owner is never invitable. */
const ADMIN_ROLES = ['governance', 'compliance', 'operations', 'auditor', 'custody-operator'] as const
const EXPIRY_DAYS = [1, 7, 30] as const
const STATUSES: InvitationStatus[] = ['pending', 'accepted', 'revoked', 'expired']
const KIND_LABEL: Record<InvitationKind, string> = { 'dapp-builder': 'Dapp builder', 'node-admin': 'Platform admin' }
const SELECT_CLASS = 'min-h-11 w-full rounded-none border border-input bg-background px-3 text-sm'

const NO_ACTIVATION = 'No admin can activate this yet: the node has no root key.'

/** `a***@example.com`: enough to confirm the recipient without repeating the address. */
function maskEmail(address: string) {
  const at = address.indexOf('@')
  return at > 0 ? `${address[0]}***${address.slice(at)}` : '***'
}

function statusTone(status: InvitationStatus) {
  return status === 'pending' ? 'ready' : status === 'accepted' ? 'neutral' : 'attention'
}

export default function OperatorInvitationsPage() {
  const [filter, setFilter] = useState<'' | InvitationStatus>('')
  const { data, error, loading, reload } = useOperatorResource<OperatorInvitationList>(
    filter ? `invitations?status=${filter}` : 'invitations', 'Invitations could not be read.')
  const mutation = useOperatorMutation()
  const [creating, setCreating] = useState(false)
  const [kind, setKind] = useState<InvitationKind>('dapp-builder')
  const [email, setEmail] = useState('')
  const [displayName, setDisplayName] = useState('')
  const [role, setRole] = useState<string>(ADMIN_ROLES[0])
  const [verified, setVerified] = useState(true)
  const [days, setDays] = useState<number>(7)
  const [note, setNote] = useState('')
  const [sendEmail, setSendEmail] = useState(true)
  const [created, setCreated] = useState<OperatorInvitationCreated | null>(null)
  const [copied, setCopied] = useState(false)
  const [revoking, setRevoking] = useState<string | null>(null)

  /** Every field back to its default, so one invite's kind or role never leaks into the next. */
  function resetForm() {
    setKind('dapp-builder'); setEmail(''); setDisplayName(''); setRole(ADMIN_ROLES[0]); setVerified(true)
    setDays(7); setNote(''); setSendEmail(true)
  }

  function openForm() {
    resetForm()
    mutation.setError(null)
    setCreating(true)
  }

  async function create() {
    const body: Record<string, unknown> = { kind, expiresInHours: days * 24 }
    if (email.trim()) {
      body.email = email.trim()
      if (!sendEmail) body.sendEmail = false
    }
    if (displayName.trim()) body.displayName = displayName.trim()
    if (note.trim()) body.note = note.trim()
    if (kind === 'node-admin') body.nodeAdminRole = role
    else body.verified = verified
    const result = await mutation.run<OperatorInvitationCreated>('invitations', 'POST', body)
    if (!result) return
    // The token lives only in this state: the list endpoint never returns it again.
    setCreated(result)
    setCopied(false)
    setCreating(false)
    resetForm()
    void reload()
  }

  async function revoke(id: string) {
    const result = await mutation.run<{ id: string; status: string }>(`invitations/${id}/revoke`, 'POST', {})
    if (!result) return
    setRevoking(null)
    void reload()
  }

  async function copyLink() {
    if (!created) return
    try {
      await navigator.clipboard.writeText(created.inviteUrl)
      setCopied(true)
    } catch {
      mutation.setError('The link could not be copied. Select it and copy it manually.')
    }
  }

  const items: OperatorInvitation[] = data?.items ?? []
  const noActivation = data?.activationAvailable === false
  const grantsAdmin = kind === 'node-admin'

  return (
    <div className="flex flex-col gap-8">
      <OperatorPageHeader eyebrow="Access" title="Invitations"
        description="Invite dapp builders and platform admins. Each link works once."
        onRefresh={() => void reload()} refreshing={loading} />
      {(error || (mutation.error && !creating)) && <OperatorError message={(mutation.error && !creating ? mutation.error : error)!} onRetry={() => void reload()} />}

      {created && (
        <FlatCard role="status" aria-label="New invitation link">
          <CardHeader><CardTitle>Invitation created</CardTitle></CardHeader>
          <CardContent className="space-y-3 text-sm">
            <Label htmlFor="invite-link">Invite link</Label>
            <div className="flex gap-2">
              <Input id="invite-link" readOnly value={created.inviteUrl} className="min-h-11 rounded-none font-mono" onFocus={event => event.currentTarget.select()} />
              <Button type="button" className="min-h-11 rounded-none" onClick={() => void copyLink()}>
                <Copy className="mr-2 h-4 w-4" aria-hidden="true" />{copied ? 'Copied' : 'Copy link'}
              </Button>
            </div>
            {created.email && created.emailSent && <p>Sent to {maskEmail(created.email)}</p>}
            {created.email && created.emailStatus === 'failed' && <p role="alert" className="text-destructive">The email could not be sent. Copy the link and send it yourself.</p>}
            <p className="font-medium">This link will not be shown again.</p>
            <Button type="button" variant="outline" className="rounded-none" onClick={() => setCreated(null)}>Done</Button>
          </CardContent>
        </FlatCard>
      )}

      <div className="flex flex-wrap items-end justify-between gap-3">
        <div className="w-48">
          <Label htmlFor="invite-status-filter">Status</Label>
          <select id="invite-status-filter" className={SELECT_CLASS} value={filter} onChange={event => setFilter(event.target.value as '' | InvitationStatus)}>
            <option value="">All</option>
            {STATUSES.map(status => <option key={status} value={status}>{status[0].toUpperCase() + status.slice(1)}</option>)}
          </select>
        </div>
        {!creating && <Button type="button" className="min-h-11 rounded-none" onClick={openForm}><Plus className="mr-2 h-4 w-4" aria-hidden="true" />Create invite</Button>}
      </div>

      {creating && (
        <FlatCard>
          <CardHeader><CardTitle>Create invite</CardTitle></CardHeader>
          <CardContent>
            <form className="grid gap-4 sm:grid-cols-2" onSubmit={event => { event.preventDefault(); void create() }}>
              <div>
                <Label htmlFor="invite-kind">Kind</Label>
                <select id="invite-kind" className={SELECT_CLASS} value={kind} onChange={event => setKind(event.target.value as InvitationKind)}>
                  <option value="dapp-builder">Dapp builder</option>
                  <option value="node-admin">Platform admin</option>
                </select>
              </div>
              {kind === 'node-admin' ? (
                <div>
                  <Label htmlFor="invite-role">Role</Label>
                  <select id="invite-role" className={SELECT_CLASS} value={role} onChange={event => setRole(event.target.value)}>
                    {ADMIN_ROLES.map(name => <option key={name} value={name}>{name}</option>)}
                  </select>
                </div>
              ) : (
                <div className="flex items-start gap-3 pt-6">
                  <input id="invite-verified" type="checkbox" className="mt-1 h-4 w-4" checked={verified} onChange={event => setVerified(event.target.checked)} />
                  <div>
                    <Label htmlFor="invite-verified">Verified</Label>
                    <p className="text-xs text-muted-foreground">Skips identity verification, including for real-value actions</p>
                  </div>
                </div>
              )}
              <div>
                <Label htmlFor="invite-email">Email (optional)</Label>
                <Input id="invite-email" type="email" className="min-h-11 rounded-none" value={email} maxLength={254} onChange={event => setEmail(event.target.value)} aria-describedby="invite-email-note" />
                <p id="invite-email-note" className="mt-1 text-xs text-muted-foreground">Role and verification apply after they confirm this address.</p>
              </div>
              {email.trim() && (
                <div className="flex items-start gap-3 sm:col-span-2">
                  <input id="invite-send-email" type="checkbox" className="mt-1 h-4 w-4" checked={sendEmail} onChange={event => setSendEmail(event.target.checked)} />
                  <Label htmlFor="invite-send-email">Email this invite</Label>
                </div>
              )}
              <div>
                <Label htmlFor="invite-name">Display name (optional)</Label>
                <Input id="invite-name" className="min-h-11 rounded-none" value={displayName} maxLength={80} onChange={event => setDisplayName(event.target.value)} />
              </div>
              <div>
                <Label htmlFor="invite-expiry">Expires in</Label>
                <select id="invite-expiry" className={SELECT_CLASS} value={days} onChange={event => setDays(Number(event.target.value))}>
                  {EXPIRY_DAYS.map(count => <option key={count} value={count}>{count === 1 ? '1 day' : `${count} days`}</option>)}
                </select>
              </div>
              <div>
                <Label htmlFor="invite-note">Note (optional)</Label>
                <Input id="invite-note" className="min-h-11 rounded-none" value={note} maxLength={500} onChange={event => setNote(event.target.value)} />
              </div>
              <p role="status" className="text-sm font-medium sm:col-span-2">
                {grantsAdmin ? `Grants platform admin access with the ${role} role.` : 'Grants a dapp builder account.'}
              </p>
              {kind === 'node-admin' && noActivation && <p role="status" className="text-sm text-muted-foreground sm:col-span-2">{NO_ACTIVATION}</p>}
              {mutation.error && <p role="alert" className="text-sm text-destructive sm:col-span-2">{mutation.error}</p>}
              <div className="flex gap-2 sm:col-span-2">
                <Button type="submit" className="min-h-11 rounded-none" disabled={mutation.busy}>{grantsAdmin ? 'Create admin invite' : 'Create invite'}</Button>
                <Button type="button" variant="outline" className="min-h-11 rounded-none" onClick={() => setCreating(false)}>Cancel</Button>
              </div>
            </form>
          </CardContent>
        </FlatCard>
      )}

      {loading && !data ? <OperatorLoading label="Reading invitations" /> : items.length === 0 ? (
        !error && <p className="text-sm text-muted-foreground">No invitations{filter ? ` with status ${filter}` : ''}.</p>
      ) : (
        <div className="overflow-x-auto border border-border">
          <table className="w-full text-left text-sm">
            <caption className="sr-only">Platform invitations</caption>
            <thead className="border-b border-border text-xs uppercase text-muted-foreground">
              <tr>
                {['Invitee', 'Kind', 'Role', 'Verified', 'Status', 'Expires', 'Created by', ''].map(heading => <th key={heading || 'actions'} scope="col" className="px-3 py-2 font-medium">{heading || <span className="sr-only">Actions</span>}</th>)}
              </tr>
            </thead>
            <tbody>
              {items.map(item => (
                <tr key={item.id} className="border-b border-border last:border-0">
                  <td className="px-3 py-2">{item.email || item.displayName || 'Anyone with the link'}{item.email && item.displayName ? <span className="block text-xs text-muted-foreground">{item.displayName}</span> : null}</td>
                  <td className="px-3 py-2">{KIND_LABEL[item.kind]}{item.kind === 'node-admin' && item.status === 'pending' && noActivation ? <span className="block text-xs text-muted-foreground">{NO_ACTIVATION}</span> : null}</td>
                  <td className="px-3 py-2">{item.nodeAdminRole ?? '—'}</td>
                  <td className="px-3 py-2">{item.kind === 'dapp-builder' ? (item.verified ? 'Yes' : 'No') : '—'}</td>
                  <td className="px-3 py-2"><StatusPill tone={statusTone(item.status)}>{item.status}</StatusPill></td>
                  <td className="px-3 py-2">{formatOperatorDate(item.expiresAt)}</td>
                  <td className="px-3 py-2">{item.createdBy}</td>
                  <td className="px-3 py-2">
                    {item.status === 'pending' && (revoking === item.id ? (
                      <span className="flex items-center gap-2">
                        <Button type="button" size="sm" variant="destructive" className="rounded-none" disabled={mutation.busy} onClick={() => void revoke(item.id)}>Confirm revoke</Button>
                        <Button type="button" size="sm" variant="outline" className="rounded-none" onClick={() => setRevoking(null)}>Keep</Button>
                      </span>
                    ) : (
                      <Button type="button" size="sm" variant="outline" className="rounded-none" aria-label={`Revoke invitation for ${item.email || item.displayName || item.id}`} onClick={() => setRevoking(item.id)}>Revoke</Button>
                    ))}
                  </td>
                </tr>
              ))}
            </tbody>
          </table>
        </div>
      )}
    </div>
  )
}
