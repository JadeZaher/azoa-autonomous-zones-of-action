#!/usr/bin/env node
// Run after the C# route map changes: refreshes route permissions in tools/node-admin-tools/manifest.json.
import { readRouteMapFromRepo } from './route-map.mjs'
import { readManifest, syncManifestRoutes, writeManifest } from './manifest-routes.mjs'

const manifest = syncManifestRoutes(readManifest(), readRouteMapFromRepo())
writeManifest(manifest)
console.log(`manifest.json: ${manifest.tools.length} tools, ${manifest.tools.reduce((count, tool) => count + tool.routes.length, 0)} routes synced`)
