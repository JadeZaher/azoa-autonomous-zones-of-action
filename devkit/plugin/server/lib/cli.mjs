import os from 'node:os'
import readline from 'node:readline'
import { AzoaError, NOT_SIGNED_IN, signedCall } from './api.mjs'
import { DEFAULT_API_URL, isLoopback, isTrustedOrigin, requestedApiUrl } from './config.mjs'
import { completePairing, startPairing } from './pairing.mjs'
import { registerSecret, scrub } from './scrub.mjs'

const KEY_FORMAT = /^azoa_[0-9a-f]{64}$/
// C0 (including ESC and newlines), DEL and C1 controls: nothing the server sends may steer the terminal.
const CONTROLS = /[\u0000-\u001f\u007f-\u009f]/g

/** The one place CLI text is written: scrubbed, controls stripped, one line per call. */
function writer(stream) {
  return (text) => stream.write(`${scrub(text).replace(CONTROLS, '')}\n`)
}

/** Ask a yes/no question on a real terminal; refuse when there is none. */
function confirmOnTerminal(stdin, stdout) {
  return async (question) => {
    if (!stdin.isTTY) throw new AzoaError('This needs an interactive terminal to confirm. Run it yourself in your own terminal.')
    const lines = readline.createInterface({ input: stdin, output: stdout })
    const answer = await new Promise((resolve) => lines.question(`${question} [y/N] `, resolve))
    lines.close()
    return /^y(es)?$/i.test(answer.trim())
  }
}

/** Read one line without echo. Only called on a TTY. */
function readSecret(stdin, stdout, prompt) {
  return new Promise((resolve) => {
    stdout.write(prompt)
    let entered = ''
    stdin.setRawMode(true)
    stdin.resume()
    const onData = (chunk) => {
      for (const character of chunk.toString('utf8')) {
        if (character === '\r' || character === '\n' || character === '\u0004') {
          stdin.setRawMode(false)
          stdin.pause()
          stdin.off('data', onData)
          stdout.write('\n')
          return resolve(entered)
        }
        if (character === '\u0003') process.exit(130)
        entered = character === '\u007f' || character === '\b' ? entered.slice(0, -1) : entered + character
      }
    }
    stdin.on('data', onData)
  })
}

async function whoamiLine(context) {
  const who = await signedCall(context, 'GET', '/api/devkit/whoami')
  return { who, name: String(who.displayName || who.keyName || 'your AZOA account') }
}

/** A bad date from the server must never throw after the key is saved. The date is UTC, like the API keys page. */
function expiryText(expiresAt) {
  const time = Date.parse(expiresAt)
  return Number.isNaN(time) ? '' : ` Key expires ${new Date(time).toISOString().slice(0, 10)} (UTC).`
}

/** Shown on the approval-page review card and in the key name; the host name is sent only when AZOA_DEVKIT_INCLUDE_HOSTNAME=1. The server keeps ASCII letters, digits, space, hyphen and underscore only. */
function clientName(env) {
  const chosen = env.AZOA_DEVKIT_CLIENT_NAME || (env.AZOA_DEVKIT_INCLUDE_HOSTNAME === '1' ? `Coding tool on ${os.hostname()}` : 'Coding tool')
  return chosen.replace(/[^A-Za-z0-9 _-]+/g, '-').slice(0, 40).trim() || 'Coding harness'
}

/** Origin is fixed by the launching environment (AZOA_API_URL); there is no flag. */
async function login({ context, flags, stdin, stdout, emit, confirm }) {
  const apiUrl = requestedApiUrl(context.env) ?? DEFAULT_API_URL
  const custom = apiUrl !== DEFAULT_API_URL && !isLoopback(apiUrl)

  if (custom && !(await confirm(`AZOA_API_URL points at ${apiUrl}, not the standard AZOA address. Sign in there?`))) {
    throw new AzoaError('Cancelled.')
  }
  const existing = context.store.loadSession()
  const existingOrigin = existing && isTrustedOrigin(existing.apiUrl, context.env) ? existing.apiUrl : existing && 'an unrecognised address'
  const expired = existing?.expiresAt && Date.parse(existing.expiresAt) <= context.now()
  if (existing && !expired && existingOrigin !== apiUrl) {
    if (!(await confirm(`You are signed in to ${existingOrigin}. Replace that with ${apiUrl}?`))) throw new AzoaError('Cancelled.')
  }

  if (flags.paste) {
    if (!stdin.isTTY) throw new AzoaError('--paste needs an interactive terminal. Run it yourself in your own terminal; it is never run through a tool.')
    const key = (await readSecret(stdin, stdout, 'Paste your AZOA key (hidden): ')).trim()
    registerSecret(key)
    if (!KEY_FORMAT.test(key)) throw new AzoaError('That does not look like an AZOA key.')
    context.store.saveSession({ apiUrl, key })
    try {
      const { who, name } = await whoamiLine(context)
      context.store.saveSession({ apiUrl, key, expiresAt: who.expiresAt, scopes: who.scopes })
      return `Signed in as ${name}.${expiryText(who.expiresAt)}`
    } catch (error) {
      context.store.deleteSession()
      throw error
    }
  }

  const pairing = await startPairing(context, apiUrl, clientName(context.env))
  emit(`Open ${pairing.verificationUrl}`)
  if (pairing.pageCheck === 'check') emit(`This is not the standard AZOA address. Check that ${new URL(pairing.verificationUrl).origin} is the node you expect before typing the code.`)
  emit(`Type this code there: ${pairing.userCode}`)
  emit('Approve only if you just ran this command. Waiting...')
  const { expiresAt } = await completePairing(context, apiUrl, pairing)
  try {
    const { name } = await whoamiLine(context)
    return `Signed in as ${name}.${expiryText(expiresAt)}`
  } catch {
    return `Signed in.${expiryText(expiresAt)}`
  }
}

async function logout({ context }) {
  if (!context.store.loadSession()) throw new AzoaError('Not signed in, so there is nothing to sign out of.')
  let revoked = true
  try {
    await signedCall(context, 'DELETE', '/api/devkit/session')
  } catch {
    revoked = false
  } finally {
    context.store.deleteSession()
  }
  return revoked
    ? 'Signed out. The key is revoked and removed from this machine.'
    : 'Removed the key from this machine, but AZOA could not confirm it was revoked. Revoke it on the API keys page.'
}

async function whoami({ context }) {
  if (!context.store.loadSession()) throw new AzoaError(NOT_SIGNED_IN)
  const { who, name } = await whoamiLine(context)
  return `Signed in as ${name}. Scopes: ${(Array.isArray(who.scopes) ? who.scopes : []).join(', ')}.${expiryText(who.expiresAt)} ${who.isTestEnvironment ? 'Test network.' : 'NOT a test network.'}`
}

function parseArguments(argv) {
  const flags = {}
  const positional = []
  for (const argument of argv) {
    if (argument === '--paste') flags.paste = true
    else positional.push(argument)
  }
  return { command: positional[0], flags }
}

/** Run one CLI command. Returns the exit code; every line written passes through one scrubbing, control-stripping writer. */
export async function runCli(argv, { context, stdin = process.stdin, stdout = process.stdout, stderr = process.stderr, confirm }) {
  const { command, flags } = parseArguments(argv)
  const emit = writer(stdout)
  const emitError = writer(stderr)
  const commands = { login, logout, whoami }
  if (!commands[command]) {
    emitError('Usage: azoa-devkit login [--paste] | logout | whoami   (API origin: AZOA_API_URL)')
    return 2
  }
  try {
    emit(await commands[command]({ context, flags, stdin, stdout, emit, confirm: confirm ?? confirmOnTerminal(stdin, stdout) }))
    return 0
  } catch (error) {
    emitError(String(error?.message ?? error))
    return 1
  }
}
