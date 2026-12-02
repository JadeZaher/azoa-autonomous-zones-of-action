import fs from 'node:fs'
import path from 'node:path'
import { registerSecret } from './scrub.mjs'

/**
 * File-backed store under the user config dir (see mcp-server/AGENTS.md section key-store).
 * session.json holds the key; state.json holds preview hashes and idempotency keys. Both 0600.
 */
export function createStore(dir) {
  const sessionFile = path.join(dir, 'session.json')
  const stateFile = path.join(dir, 'state.json')

  function write(file, value) {
    fs.mkdirSync(dir, { recursive: true, mode: 0o700 })
    const temp = `${file}.${process.pid}.tmp`
    fs.writeFileSync(temp, JSON.stringify(value), { mode: 0o600 })
    fs.renameSync(temp, file)
  }

  function read(file) {
    try { return JSON.parse(fs.readFileSync(file, 'utf8')) } catch { return null }
  }

  return {
    dir,
    /** @returns {{apiUrl:string,key:string,name?:string,expiresAt?:string}|null} */
    loadSession() {
      const session = read(sessionFile)
      if (!session?.key || !session?.apiUrl) return null
      registerSecret(session.key)
      return session
    },
    saveSession(session) {
      registerSecret(session.key)
      write(sessionFile, session)
    },
    deleteSession() {
      fs.rmSync(sessionFile, { force: true })
    },
    loadState() {
      const state = read(stateFile)
      return { previews: state?.previews ?? {}, intents: state?.intents ?? {} }
    },
    saveState(state) {
      write(stateFile, state)
    },
  }
}
