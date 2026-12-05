// Parses Services/NodeAdmin/NodeAdminRoutePermissions.cs (+ Core/NodeAdminPermissions.cs) into plain entries.
import { readFileSync } from 'node:fs'

const PERMISSION_CONSTANT = /public const string (\w+) = "([^"]+)";/g
const ROUTE_ROW = /\["(GET|POST|PUT|PATCH|DELETE) ([^"]+)"\]\s*=\s*(?:(Read|Recent)\(NodeAdminPermissions\.(\w+)\)|new\(null,\s*(true|false)\))/g

/** @returns {{method: string, template: string, permission: string | null, recent: boolean}[]} in source order. */
export function parseRouteMap(routeMapSource, permissionsSource) {
  const permissions = new Map([...permissionsSource.matchAll(PERMISSION_CONSTANT)].map((match) => [match[1], match[2]]))
  return [...routeMapSource.matchAll(ROUTE_ROW)].map((match) => {
    const [, method, template, kind, constant, legacyRecent] = match
    if (kind === undefined) return { method, template, permission: null, recent: legacyRecent === 'true' }
    const permission = permissions.get(constant)
    if (permission === undefined) throw new Error(`Unknown permission constant ${constant} for ${method} ${template}`)
    return { method, template, permission, recent: kind === 'Recent' }
  })
}

export const ROUTE_MAP_SOURCE = new URL('../../../Services/NodeAdmin/NodeAdminRoutePermissions.cs', import.meta.url)
export const PERMISSIONS_SOURCE = new URL('../../../Core/NodeAdminPermissions.cs', import.meta.url)

export function readRouteMapFromRepo() {
  return parseRouteMap(readFileSync(ROUTE_MAP_SOURCE, 'utf8'), readFileSync(PERMISSIONS_SOURCE, 'utf8'))
}
