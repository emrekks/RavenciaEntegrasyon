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
