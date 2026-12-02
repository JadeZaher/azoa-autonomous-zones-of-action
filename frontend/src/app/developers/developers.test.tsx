import { existsSync, readFileSync } from 'node:fs'
import { dirname, join } from 'node:path'
import { fileURLToPath } from 'node:url'
import { render, screen, within } from '@testing-library/react'
import { describe, expect, it, vi } from 'vitest'
import builderRules from '@/components/action-builder/workflow-rules.json'
import { isPublicDocument, publicDocuments } from '@/content/public-documents'
import DevelopersRulesPage from './rules/page'
import DevelopersTemplatesPage from './templates/page'
import DevelopersHarnessPage from './harness/page'
import { DEVELOPER_PAGES } from './pages'

vi.mock('@/lib/azoa-auth', () => ({
  useAzoaAuth: () => ({ isAuthenticated: false, loading: false, user: null, userId: null }),
}))

const here = dirname(fileURLToPath(import.meta.url))
const repoRoot = join(here, '../../../..')
const catalogueTemplates: { id: string; name: string; steps: { label: string }[] }[] = JSON.parse(
  readFileSync(join(repoRoot, 'devkit/generated/templates.json'), 'utf8'),
).templates
const promptFiles = ['01-deposit-and-refund', '03-publish-failed']

describe('developer docs pages render the generated data', () => {
  it('Rules lists every builder rule once, each with its sentence, under the right heading', () => {
    render(<DevelopersRulesPage />)

    const rules = builderRules.rules
    const publishRules = rules.filter((rule) => rule.kind === 'publish')
    expect(document.querySelectorAll('.az-dev-rule')).toHaveLength(rules.length)
    for (const rule of rules) {
      const block = document.getElementById(rule.id)
      expect(block, rule.id).not.toBeNull()
      expect(within(block as HTMLElement).getByRole('heading', { name: rule.title })).toBeTruthy()
      expect(block?.textContent).toContain(rule.sentence)
    }
    // Publish rules show the server's message; run rules have none to show.
    for (const rule of publishRules) expect(document.getElementById(rule.id)?.textContent).toContain(rule.sample)
    expect(screen.getByText(new RegExp(`${publishRules.length} rules are checked when you publish and ${rules.length - publishRules.length} describe`))).toBeTruthy()
  })

  it('Templates shows one walkthrough per catalogue template with every step label in order', () => {
    render(<DevelopersTemplatesPage />)

    expect(document.querySelectorAll('article.az-dev-template')).toHaveLength(catalogueTemplates.length)
    for (const template of catalogueTemplates) {
      const article = document.getElementById(template.id) as HTMLElement
      expect(within(article).getByRole('heading', { level: 3 }).textContent).toContain(template.name)
      const labels = within(article).getAllByRole('listitem').map((item) => item.textContent ?? '')
      template.steps.forEach((step, index) => expect(labels[index]).toContain(step.label))
    }
  })

  it('Harness lists the ready-to-paste prompts from plugin/prompts', () => {
    render(<DevelopersHarnessPage />)

    for (const file of promptFiles) {
      const title = readFileSync(join(repoRoot, 'devkit/plugin/prompts', `${file}.md`), 'utf8').split('\n')[0].replace(/^# /, '').trim()
      expect(screen.getByRole('heading', { name: title })).toBeTruthy()
    }
    expect(screen.getByText(/never paste a key into a chat/i)).toBeTruthy()
  })

  it('every page marks itself current and offers exactly one next action', () => {
    render(<DevelopersRulesPage />)

    const nav = screen.getByRole('navigation', { name: 'Developer docs' })
    expect(within(nav).getAllByRole('link')).toHaveLength(DEVELOPER_PAGES.length)
    expect(within(nav).getByRole('link', { name: 'Rules' }).getAttribute('aria-current')).toBe('page')
    expect(screen.getByRole('link', { name: /Walk through the templates/ }).getAttribute('href')).toBe('/developers/templates')
  })
})

describe('developer docs are public and wired', () => {
  it('each page is a public document with a route file, and the next-action chain stays on real pages', () => {
    const registered = new Set(publicDocuments().map((document) => document.path))
    for (const page of DEVELOPER_PAGES) {
      expect(isPublicDocument(page.path), page.path).toBe(true)
      expect(registered.has(page.path), page.path).toBe(true)
      const route = join(here, page.path.replace('/developers', ''), 'page.tsx')
      expect(existsSync(route), route).toBe(true)
      if (!page.next.external) expect(DEVELOPER_PAGES.some((candidate) => candidate.path === page.next.href), page.next.href).toBe(true)
    }
  })
})
