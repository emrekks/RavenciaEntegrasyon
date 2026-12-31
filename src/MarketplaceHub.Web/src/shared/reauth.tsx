// The re-check a sensitive change carries: the signed-in user's password, and with an authenticator on, its 6-digit code
// or a recovery code (Ayarlar › Kullanıcılar, Google Drive Yedeği, and every reset that empties data).
import type { ApiAnswer } from './api/api-answer'
import { useQuery, useQueryClient } from '@tanstack/react-query'
import { hubApi, type Me } from './api'
import { queryKeys } from './api/query-keys'
import { inSupportView } from './support-view'

// Whether the signed-in user's authenticator is on, so the code field is shown (the same query Güvenlik uses).
export function useSecondFactorEnabled() {
  const status = useQuery({ queryKey: queryKeys.security(), queryFn: ({ signal }) => hubApi<ApiAnswer<'getAuthSecurityStatus'>>('/auth/security-status', { signal }), enabled: !inSupportView() })
  return status.data?.totpState === 'ENABLED'
}

export function reauthBody(password: string, secondFactor: string) {
  return secondFactor.trim() ? { password, ...codeBody(secondFactor) } : { password }
}

/** What was typed into the code field alone: the authenticator's six digits, else a recovery code. */
export function codeBody(secondFactor: string) {
  const digits = secondFactor.replace(/\s/g, '')
  return /^\d{6}$/.test(digits) ? { code: digits } : { recoveryCode: secondFactor.trim() }
}

// Ready to send: a password, and with an authenticator on, a code too.
export function reauthReady(password: string, secondFactor: string, mfa: boolean) {
  return password.length > 0 && (!mfa || secondFactor.trim().length > 0)
}

// Out of sight, for the browser's password manager: whose password the next field asks. Without it the browser takes the text field
// before the password ("Neden", an owner's e-mail) for the user name and writes the person's sign-in address there. The style is on
// the element itself, so no window's own input rules can bring it into view.
export function PasswordOwnerField() {
  const email = useQueryClient().getQueryData<Me>(queryKeys.me())?.email ?? ''
  return <input type="text" name="username" autoComplete="username" value={email} readOnly tabIndex={-1} aria-hidden="true" data-password-owner=""
    style={{ position: 'absolute', width: 1, height: 1, minWidth: 0, minHeight: 0, margin: 0, padding: 0, border: 0, overflow: 'hidden', clipPath: 'inset(50%)', pointerEvents: 'none' }} />
}

// The two fields in the caller's own field style: each field is a <label> holding its caption and input, or with bare
// the inputs alone (named by aria-label and placeholder) for a one-line confirmation row.
export function ReauthInputs({ idPrefix, password, onPassword, factor, onFactor, mfa, disabled, fieldClassName, inputClassName, captionClassName, bare }: {
  idPrefix: string
  password: string
  onPassword: (value: string) => void
  factor: string
  onFactor: (value: string) => void
  mfa: boolean
  disabled?: boolean
  fieldClassName?: string
  inputClassName?: string
  captionClassName?: string
  bare?: boolean
}) {
  if (bare) return <>
    <PasswordOwnerField />
    <input id={
      `${idPrefix}-password`
    }
      className={
      inputClassName
    }
      type="password"
      autoComplete="current-password"
      required
      value={
      password
    }
      disabled={
      disabled
    }
      onChange={
      event => onPassword(event.target.value)
    }
      placeholder="Parolanız"
      aria-label="Parolanız"
      title="Parolanız" />
    {
      mfa && <input id={
        `${idPrefix}-code`
      }
        className={
        inputClassName
      }
        inputMode="text"
        autoComplete="one-time-code"
        required
        value={
        factor
      }
        maxLength={
        20
      }
        disabled={
        disabled
      }
        onChange={
        event => onFactor(event.target.value)
      }
        placeholder="Doğrulama Kodu"
        aria-label="Doğrulama Kodu (6 haneli kod ya da kurtarma kodu)"
        title="Doğrulama Kodu (6 haneli kod ya da kurtarma kodu)" />
    }
  </>
  return <>
    <PasswordOwnerField />
    <label className={fieldClassName} htmlFor={`${idPrefix}-password`}>
      <span className={captionClassName}>Parolanız</span>
      <input id={`${idPrefix}-password`} className={inputClassName} type="password" autoComplete="current-password" required value={password} disabled={disabled} onChange={event => onPassword(event.target.value)} placeholder="••••••••" />
    </label>
    {mfa && <label className={fieldClassName} htmlFor={`${idPrefix}-code`}>
      <span className={captionClassName}>Doğrulama Kodu</span>
      <input id={
        `${idPrefix}-code`
      }
        className={
        inputClassName
      }
        inputMode="text"
        autoComplete="one-time-code"
        required
        value={
        factor
      }
        maxLength={
        20
      }
        disabled={
        disabled
      }
        onChange={
        event => onFactor(event.target.value)
      }
        placeholder="123456 ya da kurtarma kodu" />
    </label>}
  </>
}
