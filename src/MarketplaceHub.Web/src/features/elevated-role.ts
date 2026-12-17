import { useQueryClient } from '@tanstack/react-query'
import type { Me } from '../shared/api'
import { queryKeys } from '../shared/api/query-keys'

// The owner and administrators: the roles RoleAuthorizationMiddleware.ElevatedRoles lets write Toplu Değer Ata
// (products/bulk-field, products/bulk-attribute) and the account's Görünüm and Kargo Etiketi settings (PUT settings/appearance,
// settings/shipping-label); every other role gets 403 there. Keep the list in step with the middleware.
export const ELEVATED_ROLES = ['OWNER', 'ADMINISTRATOR'] as const

export function isElevatedRole(role: string | null | undefined) {
  return (ELEVATED_ROLES as readonly string[]).includes((role ?? '').toUpperCase())
}

// Whether the signed-in role is known to be refused those writes. The session (['me']) is read before any page renders
// and its role does not change without a new sign-in; a role not known here is not taken for a refusal (the server
// still answers for itself).
export function lacksElevatedRole(role: string | null | undefined) {
  return role != null && role !== '' && !isElevatedRole(role)
}

export function useLacksElevatedRole() {
  return lacksElevatedRole(useQueryClient().getQueryData<Me>(queryKeys.me())?.role)
}

// READONLY reads the panel with the buyers' personal data masked by the server and may not download the exports that
// carry personal data or cost prices (SEC-009: RoleAuthorizationMiddleware.CanSeePersonalData, products/transfer/export.xlsx).
export const READONLY_EXPORT_NOTE = 'Salt okunur rol dışa aktaramaz: dosyada müşteri bilgileri veya maliyet fiyatları var.'

export function isReadOnlyRole(role: string | null | undefined) {
  return (role ?? '').replace(/_/gu, '').toUpperCase() === 'READONLY'
}

export function useIsReadOnlyRole() {
  return isReadOnlyRole(useQueryClient().getQueryData<Me>(queryKeys.me())?.role)
}

// Category and value mappings are written by the owner, administrators and operations (the catalog routes' write gate,
// ApiGate.Operations in CatalogEndpoints); accounting and read-only roles get 403 there and see the gaps without pickers.
const MAPPING_ROLES: readonly string[] = ['OWNER', 'ADMINISTRATOR', 'OPERATIONS']

export function canSaveMappings(role: string | null | undefined) {
  return role == null || role === '' || MAPPING_ROLES.includes(role.toUpperCase())
}

export function useCanSaveMappings() {
  return canSaveMappings(useQueryClient().getQueryData<Me>(queryKeys.me())?.role)
}
