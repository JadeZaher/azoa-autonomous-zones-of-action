import { readFileSync } from 'node:fs'
import { join } from 'node:path'
import { describe, expect, it } from 'vitest'

const LANDING_CHROME_PATH = join(process.cwd(), 'src/components/landing/chrome.tsx')
const DOCS_PAGE_PATH = join(process.cwd(), 'src/app/developers/_components/docs-page.tsx')

describe('AZOA public landing & docs accessibility styles', () => {
  it('underlines prose links and keeps .az-btn button contrast intact inside .az-arch-body and .az-ardanova-item', () => {
    const chromeSource = readFileSync(LANDING_CHROME_PATH, 'utf8')

    expect(chromeSource).toContain(
      '.az-hero-lede a{pointer-events:auto;color:#A63D15;text-decoration:underline;text-underline-offset:3px;}',
    )
    expect(chromeSource).toContain(
      'a.az-accent{text-decoration:underline;text-underline-offset:3px;}',
    )
    expect(chromeSource).toContain(
      '.az-fed-header p a:not(.az-btn){color:#A63D15;text-decoration:underline;text-underline-offset:3px;}',
    )
    expect(chromeSource).toContain(
      '.az-ardanova-item a{color:#E08A5B;text-decoration:underline;text-underline-offset:3px;}',
    )
    expect(chromeSource).toContain('.az-arch-body{max-width:840px;min-width:0;}')
    expect(chromeSource).toContain(
      '.az-arch-body a:not(.az-btn){color:#A63D15;text-decoration:underline;text-underline-offset:3px;}',
    )
    expect(chromeSource).toContain('.az-arch-body a:not(.az-btn):hover{color:#16120D;}')
    expect(chromeSource).not.toMatch(/\.az-arch-body\s+a\s*\{/)
    expect(chromeSource).toContain(
      '.az-arch-section--dark .az-arch-body p,.az-arch-section--dark .az-arch-body li{color:#b7ad9c;}',
    )
    expect(chromeSource).toContain(
      '.az-arch-section--dark .az-arch-body a:not(.az-btn){color:#E08A5B;}',
    )
    expect(chromeSource).toContain(
      '.az-arch-section--dark .az-arch-body a:not(.az-btn):hover{color:#F2EDE3;}',
    )
  })

  it('wraps long inline/table code and Next action buttons safely on 375px viewports', () => {
    const docsSource = readFileSync(DOCS_PAGE_PATH, 'utf8')
    expect(docsSource).toContain(
      ".az-dev-table code,.az-arch-body li code,.az-arch-body p code{font-family:'IBM Plex Mono',monospace;font-size:0.9em;overflow-wrap:anywhere;}",
    )
    expect(docsSource).toContain(
      '.az-arch-body .az-btn{white-space:normal;max-width:100%;height:auto;line-height:1.35;text-align:center;}',
    )
    expect(docsSource).toContain('className="az-btn az-btn--dark az-btn--md"')
  })
})
