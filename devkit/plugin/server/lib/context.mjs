import { configDir } from './config.mjs'
import { createStore } from './store.mjs'

/** Everything with a side effect, in one object so tests can swap the clock, sleep and fetch. */
export function createContext(env = process.env, overrides = {}) {
  return {
    env,
    store: createStore(configDir(env)),
    fetchImpl: fetch,
    sleep: (milliseconds) => new Promise((resolve) => setTimeout(resolve, milliseconds)),
    now: () => Date.now(),
    ...overrides,
  }
}
