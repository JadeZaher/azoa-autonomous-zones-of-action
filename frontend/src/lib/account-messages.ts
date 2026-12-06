import { SdkErrorCode, type SdkError } from 'azoa-sdk'

/** Plain-word copy for the sign-up and sign-in forms; see AGENTS.md §Sign-up messages. */

export const PASSWORD_RULE = 'At least 8 characters, with an uppercase letter, a lowercase letter and a digit.'
export const USERNAME_RULE = '3 to 50 letters, numbers, underscores or hyphens.'

const USERNAME_PATTERN = /^[a-zA-Z0-9_-]{3,50}$/
const EMAIL_PATTERN = /^[^\s@]+@[^\s@]+\.[^\s@]+$/

/** The first problem a person can fix before anything is sent, or null when the form is sendable. */
export function validateRegistration(form: { username: string; email: string; password: string }): string | null {
  if (!USERNAME_PATTERN.test(form.username.trim())) return `Choose a username: ${USERNAME_RULE}`
  if (!EMAIL_PATTERN.test(form.email.trim())) return 'Enter a valid email address, like you@example.com.'
  if (form.password.length < 8 || !/[a-z]/.test(form.password) || !/[A-Z]/.test(form.password) || !/\d/.test(form.password))
    return `Choose a stronger password. ${PASSWORD_RULE}`
  return null
}

/** Ordered: the first matching rule wins. */
const REGISTRATION_RULES: ReadonlyArray<{ matches: (error: SdkError, text: string) => boolean; message: string }> = [
  {
    matches: (error) => error.serverCode === 'INVITATION_REQUIRED',
    message: 'Registration is by invitation. Ask the node operator for an invite link.',
  },
  {
    matches: (error) => error.serverCode === 'INVITATION_INVALID',
    message: 'This invite link is no longer valid. Ask for a new one.',
  },
  {
    matches: (error) => error.serverCode === 'SELF_REGISTRATION_DISABLED' || error.status === 403,
    message: 'Sign-ups are closed on this node. Ask the node operator for an account.',
  },
  {
    matches: (error) => error.status === 429,
    message: 'Too many attempts right now. Wait a minute and try again.',
  },
  {
    matches: (error) => error.code === SdkErrorCode.NETWORK_ERROR,
    message: 'We could not reach the node. Check your connection and try again.',
  },
  {
    matches: (error) => (error.status ?? 0) >= 500,
    message: 'The node had a problem creating your account. Try again in a moment.',
  },
  {
    matches: (_error, text) => /already be in use|already (exists|taken|registered)/i.test(text),
    message: 'That email or username is already taken. Try signing in, or choose a different one.',
  },
  {
    matches: (_error, text) => /password/i.test(text),
    message: `Choose a stronger password. ${PASSWORD_RULE}`,
  },
  {
    matches: (_error, text) => /username/i.test(text) && /reserved/i.test(text),
    message: 'That username is reserved. Choose a different one.',
  },
  {
    matches: (_error, text) => /username/i.test(text),
    message: `Choose a different username: ${USERNAME_RULE}`,
  },
  {
    matches: (_error, text) => /email/i.test(text),
    message: 'Enter a valid email address, like you@example.com.',
  },
]

const REGISTRATION_FALLBACK = 'We could not create your account. Check the details and try again.'

/** One sentence for a failed registration; never a status line, field name or raw payload. */
export function registrationErrorMessage(error: SdkError): string {
  const text = error.serverMessage ?? ''
  return REGISTRATION_RULES.find((rule) => rule.matches(error, text))?.message ?? REGISTRATION_FALLBACK
}

/** One sentence for a failed sign-in. */
export function signInErrorMessage(error: SdkError): string {
  // Nothing reached AZOA, or the wrong host answered: never read that as a wrong password.
  if (error.code === SdkErrorCode.CONFIGURATION_MISSING) return "Can't reach AZOA right now"
  if (error.status === 429) return 'Too many attempts right now. Wait a minute and try again.'
  if (error.code === SdkErrorCode.NETWORK_ERROR) return 'We could not reach the node. Check your connection and try again.'
  if ((error.status ?? 0) >= 500) return 'The node had a problem signing you in. Try again in a moment.'
  if (error.status !== undefined && ![400, 401, 403].includes(error.status)) return "Can't reach AZOA right now"
  return error.serverMessage?.trim() || 'That email and password do not match an account. Check them and try again.'
}
