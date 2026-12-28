import { useQueryClient } from '@tanstack/react-query'
import { useMemo } from 'react'
import { useIsHostWorkspace } from '../features/host-workspace'
import type { Me } from '../shared/api'
import { queryKeys } from '../shared/api/query-keys'
import { istanbulDateKey } from '../shared/format-date'
import { builtReleaseDays, type BuiltReleaseDays } from '../shared/release-notes'

/** Which release notes this workspace reads: the installation's own every one, another those for everyone from after the day it was opened (none while that day is not known). */
export type ReleaseNoteView = { owner: boolean; after: string }

export function useReleaseNoteView(): ReleaseNoteView {
  const owner = useIsHostWorkspace()
  const openedAt = useQueryClient().getQueryData<Me>(queryKeys.me())?.workspaceOpenedAt
  return useMemo(() => ({ owner, after: owner ? '' : openedAt ? istanbulDateKey(openedAt) : '9999' }), [owner, openedAt])
}

/** The days of the notes this page was built with, one entry a note, as the workspace sees them. */
export function useBuiltReleaseDays({ owner, after }: ReleaseNoteView, built: BuiltReleaseDays = builtReleaseDays) {
  return useMemo(() => owner ? built.owner : built.everyone.filter(day => day > after), [owner, after, built])
}
