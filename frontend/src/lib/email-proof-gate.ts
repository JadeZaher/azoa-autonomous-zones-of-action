const DEFERRED_KEY = 'azoa.emailProofDeferred'

/** True once the member chose "Do this later" on /confirm-email this browser session, so /overview stops redirecting. */
export function emailProofDeferred(): boolean {
  return typeof window !== 'undefined' && window.sessionStorage.getItem(DEFERRED_KEY) === '1'
}

export function deferEmailProof(): void {
  window.sessionStorage.setItem(DEFERRED_KEY, '1')
}
