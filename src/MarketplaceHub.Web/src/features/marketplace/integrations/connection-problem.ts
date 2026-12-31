export type ConnectionAuthProblem = 'credentials' | 'access' | 'gateway'
// Any code the connection's last test left: the refused credentials and access above, the read capabilities the test
// could not confirm, a marketplace that did not answer in time or limited the requests, and anything else.
export type ConnectionProblem = ConnectionAuthProblem | 'capability' | 'transient' | 'other'

// The codes a refused test or sync read leaves on the connection (adapter errors of the authentication class, plus the
// Pazarama gateway block). Webhook signature errors are about one incoming call and do not count.
const credentialCodes = /(_CREDENTIALS?_(REJECTED|INVALID|FORMAT_INVALID)|_AUTHENTICATION_FAILED|_ACCESS_TOKEN_REJECTED|_CONFIGURATION_UNAVAILABLE|_QUESTION_CREDENTIALS|_AUTH_USERNAME_SAVE_FAILED|_SHOP_NOT_PERMITTED|_APP_NOT_FOUND)$/
const accessCodes = /(_ACCESS_DENIED|_ACCESS_FORBIDDEN|_SCOPE_DENIED|_OPERATION_FORBIDDEN|_REQUIRED_READ_SCOPE)$/

export function connectionAuthProblem(code: string | null | undefined): ConnectionAuthProblem | null {
  const value = code?.trim().toUpperCase() ?? ''
  if (!value || value.startsWith('WEBHOOK_') || value.includes('_WEBHOOK_')) return null
  if (value.endsWith('_GATEWAY_BLOCKED')) return 'gateway'
  if (credentialCodes.test(value)) return 'credentials'
  if (accessCodes.test(value)) return 'access'
  return null
}

const transientCodes = /(TIMEOUT|TIMED_OUT|RATE_LIMIT|TOO_MANY_REQUESTS|QUOTA|UNAVAILABLE|SERVER_ERROR|TRANSIENT|NETWORK)/

/** Every code a connection's last test can leave, sorted; null when there is none (webhook codes are not the connection's). */
export function connectionProblem(code: string | null | undefined): ConnectionProblem | null {
  const value = code?.trim().toUpperCase() ?? ''
  if (!value || value.startsWith('WEBHOOK_') || value.includes('_WEBHOOK_')) return null
  const auth = connectionAuthProblem(value)
  if (auth) return auth
  if (value.endsWith('_REQUIRED_READ_CAPABILITY')) return 'capability'
  if (transientCodes.test(value)) return 'transient'
  return 'other'
}
