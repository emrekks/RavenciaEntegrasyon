import { describe, expect, it } from 'vitest'
import { securityPolicyAction } from './SecurityPolicySection'

// IND-002 (b): only the owner changes the switch, and turns it on only with his own authenticator on (the server refuses
// the same: PUT settings/security-policy is Owner-gated and answers MFA_REQUIRED_TO_ENFORCE).
describe('securityPolicyAction', () => {
  it('offers the change to the owner only', () => {
    expect(securityPolicyAction('ADMINISTRATOR', true, false).allowed).toBe(false)
    expect(securityPolicyAction('ADMINISTRATOR', true, false).note).toContain('yalnız hesap sahibi')
    expect(securityPolicyAction('OWNER', true, false)).toEqual({ allowed: true, note: '' })
  })

  it('asks the owner to set up his authenticator before turning it on, never before turning it off', () => {
    expect(securityPolicyAction('OWNER', false, false).allowed).toBe(false)
    expect(securityPolicyAction('OWNER', false, false).note).toContain('Authenticator')
    expect(securityPolicyAction('OWNER', false, true).allowed).toBe(true)
  })
})
