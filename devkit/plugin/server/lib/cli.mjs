import { AzoaError, signedCall } from './api.mjs'
import { DEFAULT_API_URL, requestedApiUrl } from './config.mjs'
import { completePairing, startPairing } from './pairing.mjs'
import { registerSecret, scrub } from './scrub.mjs'

const KEY_FORMAT = /^azoa_[0-9a-f]{64}$/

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
  return { who, name: who.displayName || who.keyName || 'your AZOA account' }
}

const expiryText = (expiresAt) => (expiresAt ? ` Key expires ${new Date(expiresAt).toISOString().slice(0, 10)}.` : '')

async function login({ context, flags, stdin, stdout }) {
  const apiUrl = requestedApiUrl(context.env, flags.apiUrl) ?? DEFAULT_API_URL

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

  const pairing = await startPairing(context, apiUrl, 'Coding harness')
  stdout.write(`Open ${pairing.verificationUrl}\nType this code there: ${pairing.userCode}\nApprove only if you just ran this command. Waiting...\n`)
  const { expiresAt } = await completePairing(context, apiUrl, pairing)
  try {
    const { name } = await whoamiLine(context)
    return `Signed in as ${name}.${expiryText(expiresAt)}`
  } catch {
    return `Signed in.${expiryText(expiresAt)}`
  }
}

async function logout({ context }) {
  if (!context.store.loadSession()) return 'Not signed in.'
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
  if (!context.store.loadSession()) return 'Not signed in. Run /azoa:login.'
  const { who, name } = await whoamiLine(context)
  return `Signed in as ${name}. Scopes: ${(who.scopes ?? []).join(', ')}.${expiryText(who.expiresAt)} ${who.isTestEnvironment ? 'Test network.' : 'NOT a test network.'}`
}

function parseArguments(argv) {
  const flags = {}
  const positional = []
  for (let index = 0; index < argv.length; index += 1) {
    if (argv[index] === '--api-url') flags.apiUrl = argv[++index]
    else if (argv[index] === '--paste') flags.paste = true
    else positional.push(argv[index])
  }
  return { command: positional[0], flags }
}

/** Run one CLI command. Returns the exit code; every line written passes through scrub. */
export async function runCli(argv, { context, stdin = process.stdin, stdout = process.stdout, stderr = process.stderr }) {
  const { command, flags } = parseArguments(argv)
  const commands = { login, logout, whoami }
  if (!commands[command]) {
    stderr.write('Usage: azoa-devkit login [--paste] [--api-url <url>] | logout | whoami\n')
    return 2
  }
  try {
    stdout.write(`${scrub(await commands[command]({ context, flags, stdin, stdout }))}\n`)
    return 0
  } catch (error) {
    stderr.write(`${scrub(error?.message ?? error)}\n`)
    return 1
  }
}
