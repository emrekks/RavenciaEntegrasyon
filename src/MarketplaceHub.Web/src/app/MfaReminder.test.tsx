import { act } from 'react'
import { createRoot, type Root } from 'react-dom/client'
import { MemoryRouter } from 'react-router'
import { afterEach, beforeEach, describe, expect, it } from 'vitest'
import type { Me } from '../shared/api'
import { isSetupScreen, MfaReminder, mfaSetupHref, needsMfaReminder } from './MfaReminder'

const me = (overrides: Partial<Me> = {}): Me => ({ id: 'u1', email: 'sahip@example.com', displayName: 'Sahip', role: 'OWNER', state: 'ACTIVE', tenantId: 't1', twoFactorEnabled: false, mfaRequired: false, ...overrides })

let container: HTMLDivElement
let root: Root
const render = (current: Me, path = '/dashboard') => act(() => root.render(<MemoryRouter initialEntries={[path]}><MfaReminder me={current} /></MemoryRouter>))
const strip = () => container.querySelector('.rv-mfa-reminder')

beforeEach(() => {
  ;(globalThis as typeof globalThis & { IS_REACT_ACT_ENVIRONMENT: boolean }).IS_REACT_ACT_ENVIRONMENT = true
  sessionStorage.clear()
  container = document.createElement('div')
  document.body.append(container)
  root = createRoot(container)
})
afterEach(() => { act(() => root.unmount()); container.remove() })

// IND-002 (a): an owner or administrator without an authenticator is reminded on every page, with one click to the setup.
describe('MfaReminder', () => {
  it('is for an owner or administrator without an authenticator only', () => {
    expect(needsMfaReminder(me())).toBe(true)
    expect(needsMfaReminder(me({ role: 'ADMINISTRATOR' }))).toBe(true)
    expect(needsMfaReminder(me({ twoFactorEnabled: true }))).toBe(false)
    expect(needsMfaReminder(me({ role: 'OPERATIONS' }))).toBe(false)
    expect(needsMfaReminder(me({ state: 'MFA_CHALLENGE' }))).toBe(false)
    // An answer of an older API without the field does not raise it.
    expect(needsMfaReminder(me({ twoFactorEnabled: undefined }))).toBe(false)
  })

  it('links to the Authenticator setup and hides for this tab only', () => {
    render(me())
    expect(strip()?.textContent).toContain('İki Adımlı Doğrulama Kapalı')
    expect(container.querySelector('a')?.getAttribute('href')).toBe(mfaSetupHref)
    const later = Array.from(container.querySelectorAll('button')).find(item => item.textContent === 'Bu Oturumda Gizle')!
    act(() => later.click())
    expect(strip()).toBeNull()
    expect(Object.keys(sessionStorage).some(key => key.startsWith('rv-mfa-reminder-later'))).toBe(true)
    // A new mount in the same tab stays hidden; a new tab (empty sessionStorage) shows it again.
    act(() => root.unmount()); root = createRoot(container)
    render(me())
    expect(strip()).toBeNull()
    sessionStorage.clear()
    act(() => root.unmount()); root = createRoot(container)
    render(me())
    expect(strip()).not.toBeNull()
  })

  it('cannot be hidden while the second factor is required', () => {
    sessionStorage.clear()
    render(me({ mfaRequired: true }))
    expect(strip()?.textContent).toContain('İki Adımlı Doğrulama Zorunlu')
    expect(Array.from(container.querySelectorAll('button')).some(item => item.textContent === 'Bu Oturumda Gizle')).toBe(false)
  })

  it('stays away on the Authenticator screen, which shows the setup itself', () => {
    render(me(), mfaSetupHref)
    expect(strip()).toBeNull()
    expect(isSetupScreen('/settings', '?tab=auth')).toBe(true)
    expect(isSetupScreen('/settings', '?tab=sessions')).toBe(false)
    expect(isSetupScreen('/orders', '')).toBe(false)
  })
})
