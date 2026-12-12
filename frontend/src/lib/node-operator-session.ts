/** Display-only: whether the stored session JWT is a node-operator token (server policy "Operator" stays authoritative). */
export function storedSessionIsNodeOperator(storage: Pick<Storage, 'getItem'> = localStorage): boolean {
  try {
    const token = storage.getItem('azoa_token') ?? storage.getItem('token')
    const payload = token?.split('.')[1]
    if (!payload) return false
    const claims = JSON.parse(atob(payload.replace(/-/g, '+').replace(/_/g, '/'))) as { token_use?: unknown; scope?: unknown }
    const scopes = Array.isArray(claims.scope) ? claims.scope : typeof claims.scope === 'string' ? claims.scope.split(/[ ,]+/) : []
    return claims.token_use === 'node_operator' && scopes.includes('operator:admin')
  } catch {
    return false
  }
}
