#!/usr/bin/env node
// MCP stdio entry. Logs go to stderr only; stdout is the protocol channel.
import { createContext } from './lib/context.mjs'
import { serve } from './lib/mcp.mjs'
import { scrub } from './lib/scrub.mjs'

// A stray failure must not take the server down mid-session.
for (const event of ['uncaughtException', 'unhandledRejection']) {
  process.on(event, (error) => process.stderr.write(`azoa-devkit: ${scrub(error?.message ?? error)}\n`))
}

await serve({ input: process.stdin, output: process.stdout, context: createContext() })
