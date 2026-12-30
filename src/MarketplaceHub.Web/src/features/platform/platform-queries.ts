import { hubApi } from '../../shared/api'
import { queryKeys } from '../../shared/api/query-keys'
import type { TenantList } from './platform-tenants'

/** The installation's firms, the counts over them and how full the server is: the Admin Paneli's menu, Firmalar and Sunucu read the same answer. */
export const platformTenantsQuery = { queryKey: queryKeys.platformTenants(), queryFn: ({ signal }: { signal: AbortSignal }) => hubApi<TenantList>('/platform/tenants', { signal }), retry: false }
