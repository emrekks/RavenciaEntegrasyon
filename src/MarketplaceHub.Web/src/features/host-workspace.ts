import { useQueryClient } from '@tanstack/react-query'
import type { Me } from '../shared/api'
import { queryKeys } from '../shared/api/query-keys'

// The installation's own workspace (Me.hostWorkspace, HostWorkspace on the server) keeps what is its owner's alone: the server's backup,
// the size chart's design, the trials and how often the marketplaces are read. The server refuses every other workspace with 403; a session
// that does not say it (an API from before the field) is not taken for a refusal.
export function useIsHostWorkspace() {
  return useQueryClient().getQueryData<Me>(queryKeys.me())?.hostWorkspace !== false
}
