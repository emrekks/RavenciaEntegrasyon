import type { QueryClient } from '@tanstack/react-query'
import type { Me } from '../shared/api'
import { queryKeys } from '../shared/api/query-keys'
import { resumeQuerySnapshot } from '../shared/query-snapshot'

/** The same person is signed in to the same workspace again: the page held behind a window goes on. */
export async function resumeSession(client: QueryClient, current: Me, onResumed: () => void) {
  // An older question still on its way may name the account that was open before.
  await client.cancelQueries({ queryKey: queryKeys.me() })
  client.setQueryData(queryKeys.me(), current)
  // The reload snapshot is written again for this session (it stopped when the session ended).
  resumeQuerySnapshot(client, current.tenantId, current.id)
  onResumed()
  // The screens read what the server holds again; a write that failed is not sent again by itself.
  void client.invalidateQueries({ predicate: query => query.queryKey[0] !== 'me', refetchType: 'active' })
}
