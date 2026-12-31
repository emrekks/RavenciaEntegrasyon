import { useQueryClient } from '@tanstack/react-query'
import type { Me } from '../api'
import { queryKeys } from '../api/query-keys'

// No invoice goes out without the owner's approval: issuing an e-invoice, cancelling it, and sending or removing its
// link at the marketplace are for the owner and administrators (RoleAuthorizationMiddleware answers the other roles
// 403). The session (['me']) is loaded before any page renders and its role does not change without a new sign-in.
// Not a bare literal: the build would write the sentence out again at each of its uses (1 KiB of the bundle budget).
export const invoiceSendDeniedReason = ['Fatura kesme, iptal ve pazaryerine gönderme yalnız sahip ve yöneticiler içindir.'][0]

export function canSendInvoices(role: string | null | undefined) {
  return ['OWNER', 'ADMINISTRATOR'].includes((role ?? '').toUpperCase())
}

export function useCanSendInvoices() {
  return canSendInvoices(useQueryClient().getQueryData<Me>(queryKeys.me())?.role)
}
