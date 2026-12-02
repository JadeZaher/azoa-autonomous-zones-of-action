import { randomBytes } from 'node:crypto'
import fs from 'node:fs'
import path from 'node:path'
import { registerSecret } from './scrub.mjs'

let warnedLooseMode = false

/**
 * File-backed store under the user config dir (see mcp-server/AGENTS.md section key-store).
 * session.json holds the key; state.json holds preview records and idempotency keys. Both 0600, dir 0700.
 */
export function createStore(dir) {
  const sessionFile = path.join(dir, 'session.json')
  const stateFile = path.join(dir, 'state.json')

  /** Random temp name, exclusive create (never follows a planted file), mode set at creation, then renamed over the target. */
  function write(file, value) {
    fs.mkdirSync(dir, { recursive: true, mode: 0o700 })
    const temp = `${file}.${randomBytes(8).toString('hex')}.tmp`
    fs.writeFileSync(temp, JSON.stringify(value), { mode: 0o600, flag: 'wx' })
    fs.renameSync(temp, file)
  }

  function read(file) {
    try { return JSON.parse(fs.readFileSync(file, 'utf8')) } catch { return null }
  }

  /** POSIX only: tighten a looser file and say so once. Windows modes do nothing; the profile ACL applies. */
  function checkMode(file) {
    if (process.platform === 'win32') return
    try {
      if (fs.statSync(file).mode & 0o077) {
        fs.chmodSync(file, 0o600)
        if (!warnedLooseMode) {
          warnedLooseMode = true
          process.stderr.write('azoa-devkit: session.json was readable by other users; permissions tightened to 0600.\n')
        }
      }
    } catch { /* unreadable or gone: nothing to tighten */ }
  }

  let queue = Promise.resolve()

  return {
    dir,
    /** @returns {{apiUrl:string,key:string,name?:string,expiresAt?:string}|null} The caller must check the origin (see api.mjs). */
    loadSession() {
      checkMode(sessionFile)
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
    /** Serialised read-modify-write of state.json within this process: mutator edits the state, its return value is returned. */
    updateState(mutator) {
      const run = queue.then(() => {
        const state = this.loadState()
        const result = mutator(state)
        write(stateFile, state)
        return result
      })
      queue = run.catch(() => {})
      return run
    },
  }
}
