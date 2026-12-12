'use client'

import { usePathname } from 'next/navigation'
import Link from 'next/link'
import { BrandMark } from '@/components/brand-mark'
import { cn } from '@/lib/utils'
import { ScrollArea } from '@/components/ui/scroll-area'
import { Separator } from '@/components/ui/separator'
import { Sheet, SheetContent, SheetTrigger, SheetTitle } from '@/components/ui/sheet'
import type { LucideIcon } from 'lucide-react'
import {
  Terminal,
  LayoutDashboard,
  Users,
  Box,
  Wallet,
  Image,
  UserCircle,
  Link2,
  ArrowLeftRight,
  Globe,
  Search,
  Package,
  Workflow,
  KeyRound,
  Settings,
  FlaskConical,
  Coins,
  Menu,
  Database,
  ShieldAlert,
  GitMerge,
  BadgeCheck,
  BarChart3,
  Clock,
  Undo2,
  Banknote,
  Scale,
  ShieldCheck,
  PiggyBank,
  HandCoins,
  Landmark,
  ReceiptText,
  ChevronDown,
} from 'lucide-react'
import { useContext, useEffect, useState } from 'react'
import { storedSessionIsNodeOperator } from '@/lib/node-operator-session'
import { AzoaContext } from '@/lib/azoa-context'
import { DebugSwitcher } from '@/components/debug-switcher'

/** Navigation audience; see AGENTS.md §Audience. */
type NavAudience = 'all' | 'operator' | 'tenant-admin'

interface NavItem {
  href: string
  label: string
  icon: LucideIcon
  /** Overrides the owning group's `audience` for just this item. */
  audience?: NavAudience
}

interface NavGroup {
  label: string | null
  audience: NavAudience
  items: NavItem[]
}

/** Role the admin APIs (DappRoleAssignment) admit; node operators (the "Operator" policy) are the other admitted audience. */
const ADMIN_DAPP_ROLE = 'dapp:manager'

interface NavViewer {
  isTenantAdministrator: boolean
  /** Node-operator session OR a ready member holding the admin role; loading members see no admin entries. */
  canUseAdminPages: boolean
}

/** Whether this viewer may see a nav entry with this resolved audience. */
function isNavAudienceVisible(audience: NavAudience, viewer: NavViewer): boolean {
  if (audience === 'all') return true
  if (audience === 'tenant-admin') return viewer.isTenantAdministrator
  return viewer.canUseAdminPages
}

const navGroups: NavGroup[] = [
  {
    label: null,
    audience: 'all',
    items: [
      { href: '/overview', label: 'Overview', icon: LayoutDashboard },
    ],
  },
  {
    label: 'Money & Identity',
    audience: 'all',
    items: [
      { href: '/verify-identity', label: 'Verify identity', icon: ShieldCheck },
      { href: '/documents', label: 'Documents & invoices', icon: ReceiptText },
      { href: '/funds', label: 'Add funds', icon: PiggyBank },
      { href: '/cash-out', label: 'Cash out', icon: HandCoins },
      { href: '/business-verification', label: 'Business verification', icon: BadgeCheck, audience: 'tenant-admin' },
    ],
  },
  {
    label: 'Workflows & Assets',
    audience: 'all',
    items: [
      { href: '/actions', label: 'Actions', icon: Workflow },
      { href: '/wallets', label: 'Wallets', icon: Wallet },
      { href: '/nfts', label: 'NFTs', icon: Image },
      { href: '/search', label: 'Search', icon: Search },
    ],
  },
  {
    label: 'Admin',
    audience: 'operator',
    items: [
      { href: '/admin/key-rotation', label: 'Key Rotation', icon: ShieldAlert },
      // Operator-policy boards live in the operator console (QA M1); these open its sign-in.
      { href: '/operator/sagas', label: 'Saga Console', icon: GitMerge },
      { href: '/operator/parked-runs', label: 'Waiting on Settlement', icon: Clock },
      { href: '/operator/reversals', label: 'Returned Payments', icon: Undo2 },
      { href: '/operator/payouts', label: 'Cash-outs', icon: Banknote },
      { href: '/node-transparency', label: 'Node Economic Rules', icon: Scale },
    ],
  },
  {
    label: null,
    audience: 'all',
    items: [
      { href: '/users', label: 'Users', icon: Users },
      { href: '/settings', label: 'Settings', icon: Settings },
      { href: '/tests', label: 'Tests', icon: FlaskConical, audience: 'operator' },
    ],
  },
]

const advancedNavItems: NavItem[] = [
  { href: '/api-keys', label: 'API Keys', icon: KeyRound },
  { href: '/devkit-pair', label: 'Approve a coding tool', icon: Terminal },
  { href: '/action-graph-bundle', label: 'Action Graph Bundles', icon: Package },
  { href: '/holons', label: 'Holons', icon: Box },
  { href: '/fungible-mint', label: 'Fungible Mint', icon: Coins },
  { href: '/user-nfts', label: 'User NFTs', icon: UserCircle },
  { href: '/holds', label: 'Hold recovery', icon: Clock },
  { href: '/payout-balance', label: 'Payout balance', icon: Landmark, audience: 'tenant-admin' },
  { href: '/kyc', label: 'KYC Provider', icon: BadgeCheck, audience: 'tenant-admin' },
  { href: '/analytics', label: 'Analytics', icon: BarChart3 },
  // OI-84: raw holon queries are an internals surface, not a builder-facing tool.
  { href: '/holon-query', label: 'Holon Query', icon: Database, audience: 'operator' },
  // OI-84: a "DeFi" group is the platform announcing itself as a blockchain company on
  // every page load. Operator-only until a real audience picker replaces this raw label.
  { href: '/blockchain', label: 'Blockchain', icon: Link2, audience: 'operator' },
  { href: '/swap', label: 'Swap', icon: ArrowLeftRight, audience: 'operator' },
  { href: '/bridge', label: 'Bridge', icon: Globe, audience: 'operator' },
]

function NavItemLink({ item, pathname, onNavigate }: { item: NavItem; pathname: string; onNavigate?: () => void }) {
  const Icon = item.icon
  const isActive = pathname === item.href
  return (
    <Link
      href={item.href}
      onClick={onNavigate}
      className={cn(
        'flex items-center gap-3 rounded-md px-2 py-1.5 text-sm transition-colors',
        isActive
          ? 'bg-primary/10 font-medium text-primary'
          : 'text-muted-foreground hover:bg-accent hover:text-foreground'
      )}
    >
      <Icon className="h-4 w-4 shrink-0" />
      {item.label}
    </Link>
  )
}

function NavLinks({ onNavigate }: { onNavigate?: () => void }) {
  const pathname = usePathname()
  const member = useContext(AzoaContext)?.member
  const isTenantAdministrator = member?.status === 'ready' && member.isTenantAdministrator
  const [isNodeOperator, setIsNodeOperator] = useState(false)
  useEffect(() => setIsNodeOperator(storedSessionIsNodeOperator()), [])
  const viewer: NavViewer = {
    isTenantAdministrator,
    canUseAdminPages: isNodeOperator || (member?.status === 'ready' && member.dappRole === ADMIN_DAPP_ROLE),
  }

  // Resolve visible items per group first so a group hidden in full (every item's
  // resolved audience denied) renders neither its label nor a trailing separator.
  const visibleGroups = navGroups
    .map((group) => ({
      ...group,
      items: group.items.filter((item) => isNavAudienceVisible(item.audience ?? group.audience, viewer)),
    }))
    .filter((group) => group.items.length > 0)

  const visibleAdvanced = advancedNavItems.filter((item) => isNavAudienceVisible(item.audience ?? 'all', viewer))
  const advancedOpen = visibleAdvanced.some((item) => item.href === pathname)

  return (
    <ScrollArea className="h-full">
      <div className="space-y-1 px-3 py-2">
        {visibleGroups.map((group, gi) => (
          <div key={gi}>
            {group.label && (
              <p className="mb-1 mt-4 px-2 text-[11px] font-semibold uppercase tracking-wider text-muted-foreground first:mt-0">
                {group.label}
              </p>
            )}
            {group.items.map((item) => (
              <NavItemLink key={item.href} item={item} pathname={pathname} onNavigate={onNavigate} />
            ))}
            {gi < visibleGroups.length - 1 && <Separator className="mt-3" />}
          </div>
        ))}
        {visibleAdvanced.length > 0 && (
          <details open={advancedOpen} className="pt-2">
            <summary className="flex cursor-pointer list-none items-center justify-between px-2 py-1.5 text-[11px] font-semibold uppercase tracking-wider text-muted-foreground hover:text-foreground">
              <span>Builder &amp; Advanced</span>
              <ChevronDown className="h-3.5 w-3.5" aria-hidden="true" />
            </summary>
            <div className="mt-1 space-y-1">
              {visibleAdvanced.map((item) => (
                <NavItemLink key={item.href} item={item} pathname={pathname} onNavigate={onNavigate} />
              ))}
              <div className="px-2 pt-2"><DebugSwitcher /></div>
            </div>
          </details>
        )}
      </div>
    </ScrollArea>
  )
}

function Logo() {
  return (
    <div className="flex h-12 items-center gap-2.5 px-4">
      <BrandMark size={28} />
      <span className="text-sm font-bold tracking-[0.08em]">AZOA</span>
    </div>
  )
}

export function Sidebar() {
  return (
    <aside className="hidden w-56 shrink-0 flex-col border-r border-border bg-sidebar md:flex">
      <Logo />
      <Separator />
      <NavLinks />
    </aside>
  )
}

export function MobileSidebar() {
  const [open, setOpen] = useState(false)

  return (
    <Sheet open={open} onOpenChange={setOpen}>
      <SheetTrigger aria-label="Open navigation" className="inline-flex min-h-11 min-w-11 items-center justify-center rounded-md p-2 hover:bg-accent md:hidden">
        <Menu className="h-5 w-5" aria-hidden="true" />
      </SheetTrigger>
      <SheetContent side="left" className="w-56 p-0">
        <SheetTitle className="sr-only">Navigation</SheetTitle>
        <Logo />
        <Separator />
        <NavLinks onNavigate={() => setOpen(false)} />
      </SheetContent>
    </Sheet>
  )
}
