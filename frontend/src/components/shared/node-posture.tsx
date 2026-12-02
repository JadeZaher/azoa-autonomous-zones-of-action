'use client'

import { createContext, useContext, useEffect, useRef, type ReactNode } from 'react'
import type { NodePosture } from '@/lib/node-posture'

const NodePostureContext = createContext<NodePosture>('unknown')

export function useNodePosture(): NodePosture {
  return useContext(NodePostureContext)
}

const BANNER_COPY: Record<Exclude<NodePosture, 'real'>, string> = {
  test: 'Test network — nothing here has real value. Accounts and balances may be reset.',
  unknown: 'Network status unavailable — do not treat anything here as real until it is confirmed.',
}

/** Fixed footer strip; publishes its height as `--node-banner-height` so full-height layouts can leave room. */
function NodeBanner({ posture }: { posture: Exclude<NodePosture, 'real'> }) {
  const bannerRef = useRef<HTMLElement>(null)

  useEffect(() => {
    const banner = bannerRef.current
    if (!banner) return
    const root = document.documentElement
    const publishHeight = () => root.style.setProperty('--node-banner-height', `${banner.offsetHeight}px`)
    publishHeight()
    const observer = new ResizeObserver(publishHeight)
    observer.observe(banner)
    return () => {
      observer.disconnect()
      root.style.removeProperty('--node-banner-height')
    }
  }, [])

  return (
    <section
      ref={bannerRef}
      aria-label="Network status"
      data-posture={posture}
      className="fixed inset-x-0 bottom-0 z-[60] border-t border-amber-500/40 bg-[#2a2113] px-4 py-1.5 text-center font-mono text-xs leading-5 text-amber-100"
    >
      {BANNER_COPY[posture]}
    </section>
  )
}

/** Wraps every route: provides the posture and pins the banner unless the node holds real value. */
export function NodePostureProvider({ posture, children }: { posture: NodePosture; children: ReactNode }) {
  return (
    <NodePostureContext.Provider value={posture}>
      {children}
      {posture === 'real' ? null : <NodeBanner posture={posture} />}
    </NodePostureContext.Provider>
  )
}

/** Small "Test" label for amounts and balances; renders only on a test node. */
export function TestTag({ className = '' }: { className?: string }) {
  if (useNodePosture() !== 'test') return null
  return (
    <span
      className={`inline-flex items-center rounded-sm border border-amber-500/50 px-1 font-mono text-[10px] font-medium uppercase leading-4 tracking-wider text-amber-600 dark:text-amber-300 ${className}`}
    >
      Test
    </span>
  )
}

/** One sentence beside a commitment (sign-up submit); reuses `TestTag` and renders only on a test node. */
export function TestNetworkNote() {
  if (useNodePosture() !== 'test') return null
  return (
    <p className="flex items-center justify-center gap-2 text-xs text-muted-foreground">
      <TestTag />
      Your account and anything in it may be reset.
    </p>
  )
}
