import type { ReactNode } from 'react'
import Link from 'next/link'
import { BrandMark } from '@/components/brand-mark'

/** Centred single-purpose frame for the hosted OIDC screens. */
export function AuthShell({ title, children, wide = false }: { title: string; children: ReactNode; wide?: boolean }) {
  return (
    <main className="flex min-h-screen items-center justify-center bg-background p-4 sm:p-8">
      <div className={`w-full space-y-6 ${wide ? 'max-w-2xl' : 'max-w-sm'}`}>
        <Link href="/" className="flex items-center gap-2.5" aria-label="AZOA home">
          <BrandMark size={32} />
          <span className="text-lg font-bold tracking-[0.06em]">AZOA</span>
        </Link>
        <h1 className="text-2xl font-bold tracking-tight">{title}</h1>
        {children}
      </div>
    </main>
  )
}

export function ErrorNotice({ message }: { message: string | null }) {
  if (!message) return null
  return <p role="alert" className="rounded-lg border border-destructive/30 bg-destructive/5 px-4 py-3 text-sm text-destructive">{message}</p>
}
