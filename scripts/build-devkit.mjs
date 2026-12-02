// Regenerates every DevKit file from its sources. Offline, no dependencies: `node scripts/build-devkit.mjs`.
import path from 'node:path'
import { fileURLToPath } from 'node:url'
import { writeOutputs } from './build-devkit/lib.mjs'

const root = path.resolve(path.dirname(fileURLToPath(import.meta.url)), '..')
const { written, missingFixes } = writeOutputs(root)
console.log(`devkit: wrote ${written.length} files`)
if (missingFixes.length) console.warn(`devkit: no fix guidance in devkit/rule-fixes.json for: ${missingFixes.join(', ')}`)
