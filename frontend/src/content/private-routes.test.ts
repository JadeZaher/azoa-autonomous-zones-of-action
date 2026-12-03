import { readdirSync } from 'node:fs'
import path from 'node:path'
import { describe, expect, it } from 'vitest'
import { injectsRuntimeApi } from './public-documents'

const APP_DIR = path.resolve(__dirname, '../app')

/** Top-level URL segments of a route group: every folder that holds a page somewhere beneath it. */
function groupSegments(group: string): string[] {
  const root = path.join(APP_DIR, group)
  return readdirSync(root, { withFileTypes: true })
    .filter(entry => entry.isDirectory() && !entry.name.startsWith('_') && !entry.name.startsWith('('))
    .filter(entry => hasPage(path.join(root, entry.name)))
    .map(entry => entry.name)
}

function hasPage(dir: string): boolean {
  return readdirSync(dir, { withFileTypes: true }).some(entry =>
    entry.isDirectory() ? hasPage(path.join(dir, entry.name)) : /^page\.(tsx|ts)$/.test(entry.name))
}

// A signed-in route missing from PRIVATE_PREFIXES gets no runtime API origin, so login there posts to the frontend itself (404).
describe('private routes receive the browser API origin', () => {
  it.each(['(dashboard)', '(auth)'])('every %s route is covered', group => {
    const uncovered = groupSegments(group).filter(segment => !injectsRuntimeApi(`/${segment}`))
    expect(uncovered).toEqual([])
  })
})
