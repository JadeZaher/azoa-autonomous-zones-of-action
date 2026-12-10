import Link from 'next/link'
import type { ReactNode } from 'react'
import { LegalDocument } from '@/components/landing/legal'
import { DEVELOPER_PAGES } from '../pages'

const STYLES = `
.az-dev-nav{display:flex;flex-wrap:wrap;gap:8px 24px;padding:18px 32px;border-bottom:1px solid #16120D;font-family:'IBM Plex Mono',monospace;font-size:13px;letter-spacing:0.08em;}
.az-dev-nav a{color:#3d362c;text-decoration:none;padding-bottom:2px;border-bottom:2px solid transparent;}
.az-dev-nav a:hover{color:#A63D15;}
.az-dev-nav a[aria-current="page"]{color:#A63D15;border-bottom-color:#A63D15;}
.az-dev-code{margin:0 0 18px;padding:16px 18px;overflow-x:auto;background:#16120D;color:#F2EDE3;font-family:'IBM Plex Mono',monospace;font-size:14px;line-height:1.55;}
.az-dev-table{width:100%;border-collapse:collapse;margin:0 0 24px;font-size:15px;line-height:1.5;}
.az-dev-table th,.az-dev-table td{text-align:left;vertical-align:top;padding:10px 12px;border-bottom:1px solid #d8cfbf;color:#3d362c;}
.az-dev-table th{font-family:'IBM Plex Mono',monospace;font-size:12px;letter-spacing:0.1em;color:#A63D15;font-weight:500;}
.az-dev-table code,.az-arch-body li code,.az-arch-body p code{font-family:'IBM Plex Mono',monospace;font-size:0.9em;overflow-wrap:anywhere;}
.az-dev-rule,.az-dev-template{padding:20px 0;border-top:1px solid #d8cfbf;}
.az-dev-rule h3,.az-dev-template h3{margin:0 0 8px;font-size:20px;line-height:1.25;}
.az-dev-level{font-family:'IBM Plex Mono',monospace;font-size:12px;letter-spacing:0.1em;color:#A63D15;margin-left:10px;text-transform:uppercase;}
.az-arch-body .az-btn{white-space:normal;max-width:100%;height:auto;line-height:1.35;text-align:center;}
`

/** Shared frame for every developer page: header, page switcher, content, and the one next action. */
export function DevDocsPage({
  path,
  eyebrow,
  title,
  lede,
  children,
}: {
  path: string
  eyebrow: string
  title: string
  lede: string
  children: ReactNode
}) {
  const index = DEVELOPER_PAGES.findIndex((page) => page.path === path)
  const next = DEVELOPER_PAGES[index]?.next
  return (
    <LegalDocument eyebrow={eyebrow} title={title} lede={lede} active="developers">
      <style dangerouslySetInnerHTML={{ __html: STYLES }} />
      <nav className="az-dev-nav" aria-label="Developer docs">
        {DEVELOPER_PAGES.map((page) => (
          <Link key={page.path} href={page.path} aria-current={page.path === path ? 'page' : undefined}>
            {page.label}
          </Link>
        ))}
      </nav>
      {children}
      {next ? (
        <section className="az-arch-section">
          <div className="az-arch-grid">
            <div className="az-kicker">NEXT</div>
            <div className="az-arch-body">
              {next.external ? (
                <a className="az-btn az-btn--dark az-btn--md" href={next.href} target="_blank" rel="noopener noreferrer">{next.label} ↗</a>
              ) : (
                <Link className="az-btn az-btn--dark az-btn--md" href={next.href}>{next.label} →</Link>
              )}
            </div>
          </div>
        </section>
      ) : null}
    </LegalDocument>
  )
}

export function CodeBlock({ children }: { children: string }) {
  return (
    <pre className="az-dev-code" tabIndex={0}>
      <code>{children}</code>
    </pre>
  )
}
