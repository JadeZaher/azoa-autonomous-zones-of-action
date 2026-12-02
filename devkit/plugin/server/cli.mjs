#!/usr/bin/env node
// CLI entry: azoa-devkit login|logout|whoami. Run by the member (see mcp-server/AGENTS.md).
import { runCli } from './lib/cli.mjs'
import { createContext } from './lib/context.mjs'

process.exitCode = await runCli(process.argv.slice(2), { context: createContext() })
