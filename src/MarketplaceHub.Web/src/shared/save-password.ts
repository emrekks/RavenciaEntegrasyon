import type { ApiAnswer } from './api/api-answer'
import { nativeCall, nativeHas } from './native-app'

/**
 * A password sent with fetch is not a form post, so Chrome may not offer to save it; the Credential Management API asks it
 * outright. It takes the account from the field marked username and the password from new-password, else current-password.
 * Call before the form leaves the page; other browsers skip this.
 */
export function offerToSavePassword(form: HTMLFormElement) {
  const PasswordCredential = (window as { PasswordCredential?: new (form: HTMLFormElement) => Credential }).PasswordCredential
  if (!PasswordCredential || !navigator.credentials) return
  try { void navigator.credentials.store(new PasswordCredential(form)).catch(() => undefined) } catch { /* nothing to save */ }
}

/**
 * The same in the iOS app, whose web view has no Credential Management API: hands the account and the password the server has just
 * accepted to the shell once, for iOS's own "save password?" question (RavenciaShellPlugin.swift, savePassword). A sign-in is
 * offered now and then and whenever the password is newer than the phone's last question (`changedAt`, the server's time), a password
 * changed here (`changed`) every time. In a browser and in an older app nothing happens.
 */
export function offerPasswordToPhone(user: string, password: string, { changed = false, changedAt = null }: { changed?: boolean; changedAt?: string | null } = {}) {
  if (!user || !password || !nativeHas('savePassword')) return
  // Whether it was offered or saved changes nothing here, and iOS does not tell.
  nativeCall('RavenciaShell', 'savePassword', { user, password, changed, changedAt: changedAt ? Date.parse(changedAt) : null }).catch(() => undefined)
}

/**
 * The offer after a sign-in, with the server's own answer to it. Also before the second factor: the password is accepted by then, and
 * keeping it until the code is typed would hold it longer. Not a one-time password (the one that replaces it is offered), nor when the
 * answer does not say (an older server).
 */
export function offerSignInPassword(answer: Partial<ApiAnswer<'postAuthLogin'>>, user: string, password: string) {
  if (answer.mustChangePassword === false) offerPasswordToPhone(user, password, { changedAt: answer.passwordChangedAt })
}
