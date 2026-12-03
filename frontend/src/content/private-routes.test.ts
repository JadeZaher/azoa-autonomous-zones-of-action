import { readdirSync } from 'node:fs'
import path from 'node:path'
import { describe, expect, it } from 'vitest'
import { injectsRuntimeApi, isPublicDocument } from './public-documents'

const APP_DIR = path.resolve(__dirname, '../app')

function hasPage(dir: string): boolean {
  return readdirSync(dir, { withFileTypes: true }).some(entry =>
    entry.isDirectory() ? !entry.name.startsWith('_') && hasPage(path.join(dir, entry.name)) : /^page\.(tsx|ts|jsx|js)$/.test(entry.name))
}

/** URL path of every top-level segment that serves a page, looking through (route groups) at any depth; '/' stands for a root page. */
function topLevelPaths(dir: string): Set<string> {
  const found = new Set<string>()
  for (const entry of readdirSync(dir, { withFileTypes: true })) {
    if (entry.isFile() && /^page\.(tsx|ts|jsx|js)$/.test(entry.name)) found.add('/')
    if (!entry.isDirectory() || entry.name.startsWith('_') || entry.name.startsWith('@')) continue
    const inner = path.join(dir, entry.name)
    if (entry.name.startsWith('(')) topLevelPaths(inner).forEach(url => found.add(url))
    else if (hasPage(inner)) found.add(`/${entry.name}`)
  }
  return found
}

// A signed-in route missing from PRIVATE_PREFIXES gets no runtime API origin, so login there posts to the frontend itself (404).
describe('every page route is either public or receives the browser API origin', () => {
  const routes = [...topLevelPaths(APP_DIR)]

  it('finds the known groups, including nested ones', () => {
    expect(routes).toEqual(expect.arrayContaining(['/', '/login', '/overview', '/devkit-pair', '/operator', '/developers']))
  })

  it.each(routes)('%s', route => {
    expect(isPublicDocument(route) || injectsRuntimeApi(route)).toBe(true)
  })

  it('has no dynamic top-level page that would need its own prefix', () => {
    expect(routes.filter(route => route.startsWith('/['))).toEqual([])
  })
})
