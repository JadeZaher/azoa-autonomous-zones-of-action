#!/usr/bin/env node
// MCP stdio entry. Logs go to stderr only; stdout is the protocol channel.
import { createContext } from './lib/context.mjs'
import { serve } from './lib/mcp.mjs'

await serve({ input: process.stdin, output: process.stdout, context: createContext() })
