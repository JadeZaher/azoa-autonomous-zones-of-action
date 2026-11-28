'use client'

import { Button } from '@/components/ui/button'
import { Dialog, DialogContent, DialogDescription, DialogFooter, DialogHeader, DialogTitle } from '@/components/ui/dialog'
import type { MembershipView } from './oidcApi'

/** Leave-site confirmation: states what the site keeps and that deletion is a separate request. */
export function LeaveSiteDialog({ membership, open, busy, error, onOpenChange, onConfirm }: {
  membership: MembershipView
  open: boolean
  busy: boolean
  error: string | null
  onOpenChange: (open: boolean) => void
  onConfirm: () => void
}) {
  return (
    <Dialog open={open} onOpenChange={onOpenChange}>
      <DialogContent>
        <DialogHeader>
          <DialogTitle>Leave {membership.name}?</DialogTitle>
          <DialogDescription>
            Your sign-in and the permissions you gave this site end now. The site keeps any records it already holds about you.
            Asking it to delete them is a separate request to the site. If you come back, you will be asked to approve again.
          </DialogDescription>
        </DialogHeader>
        {error && <p role="alert" className="text-sm text-destructive">{error}</p>}
        <DialogFooter>
          <Button variant="outline" disabled={busy} onClick={() => onOpenChange(false)}>Stay</Button>
          <Button variant="destructive" disabled={busy} onClick={onConfirm}>{busy ? 'Leaving…' : 'Leave site'}</Button>
        </DialogFooter>
      </DialogContent>
    </Dialog>
  )
}
