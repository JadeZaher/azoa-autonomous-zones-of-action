// Fills routes[].permission/recent of tools/node-admin-tools/manifest.json from the C# route map (source "route-map" only).
import { readFileSync, writeFileSync } from 'node:fs'

export const MANIFEST_PATH = new URL('../../node-admin-tools/manifest.json', import.meta.url)

/** `/api/x/{userid}` and `api/x/{id}` compare equal: lowercase, no leading slash, placeholder names erased. */
export function routeKey(method, template) {
  return `${method.toUpperCase()} ${template.replace(/^\/+/, '').toLowerCase().replace(/\{[^}]+\}/g, '{}')}`
}

export function indexRouteMap(entries) {
  return new Map(entries.map((entry) => [routeKey(entry.method, entry.template), entry]))
}

/** Returns the manifest with every route-map route's permission/recent taken from the map; throws on a route the map lacks. */
export function syncManifestRoutes(manifest, mapEntries) {
  const index = indexRouteMap(mapEntries)
  return {
    ...manifest,
    tools: manifest.tools.map((tool) => ({
      ...tool,
      routes: tool.routes.map((route) => {
        if (route.source !== 'route-map') return route
        const found = index.get(routeKey(route.method, route.template))
        if (!found) throw new Error(`${tool.name}: ${route.method} ${route.template} is not in the C# route map`)
        return { method: route.method, template: route.template, source: route.source, permission: found.permission, recent: found.recent }
      }),
    })),
  }
}

export function readManifest() {
  return JSON.parse(readFileSync(MANIFEST_PATH, 'utf8'))
}

export function writeManifest(manifest) {
  writeFileSync(MANIFEST_PATH, `${JSON.stringify(manifest, null, 2)}\n`)
}
