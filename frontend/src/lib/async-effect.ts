/**
 * Defers an async effect starter to a microtask so synchronous setState calls
 * inside shared refresh callbacks do not execute synchronously during commit.
 */
export function scheduleEffect(fn: () => unknown): () => void {
  let cancelled = false
  void Promise.resolve().then(() => {
    if (!cancelled) {
      void fn()
    }
  })
  return () => {
    cancelled = true
  }
}
