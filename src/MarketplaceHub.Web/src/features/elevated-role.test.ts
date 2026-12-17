import { describe, expect, it } from 'vitest'
import { canSaveMappings, ELEVATED_ROLES, isElevatedRole, isReadOnlyRole, lacksElevatedRole } from './elevated-role'

describe('elevated role', () => {
  it('is the owner and administrators, as RoleAuthorizationMiddleware.ElevatedRoles', () => {
    expect([...ELEVATED_ROLES]).toEqual(['OWNER', 'ADMINISTRATOR'])
    expect(isElevatedRole('owner')).toBe(true)
    expect(isElevatedRole('ADMINISTRATOR')).toBe(true)
    expect(isElevatedRole('OPERATIONS')).toBe(false)
  })

  it('takes only a known other role for a refusal', () => {
    expect(lacksElevatedRole('OPERATIONS')).toBe(true)
    expect(lacksElevatedRole('ACCOUNTING')).toBe(true)
    expect(lacksElevatedRole('OWNER')).toBe(false)
    expect(lacksElevatedRole(null)).toBe(false)
    expect(lacksElevatedRole(undefined)).toBe(false)
  })
})

describe('read-only role (SEC-009)', () => {
  it('is READONLY in either spelling and nothing else', () => {
    expect(isReadOnlyRole('READONLY')).toBe(true)
    expect(isReadOnlyRole('read_only')).toBe(true)
    expect(isReadOnlyRole('ReadOnly')).toBe(true)
    for (const role of ['OWNER', 'ADMINISTRATOR', 'OPERATIONS', 'ACCOUNTING', '', null, undefined]) expect(isReadOnlyRole(role)).toBe(false)
  })
})

describe('canSaveMappings', () => {
  it('follows the catalog routes’ write gate (owner, administrator, operations)', () => {
    expect(['OWNER', 'administrator', 'OPERATIONS', 'ACCOUNTING', 'READONLY'].map(canSaveMappings)).toEqual([true, true, true, false, false])
    // A role not known here is not taken for a refusal: the server answers for itself.
    expect([canSaveMappings(null), canSaveMappings('')]).toEqual([true, true])
  })
})
