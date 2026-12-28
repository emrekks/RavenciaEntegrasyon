// The Hızlı Güncelle choice ("Platformlarda Güncelle" → Kaydet), kept per tenant on the server so every device sends the
// same fields to the same stores (9.1.16). A choice this browser still holds from before (localStorage) is moved there
// once, only while the server has none; the local copy goes only after the server took it. A failed move (offline, a
// role that may not save, a save from another device meanwhile) keeps the local copy, which this browser goes on using
// until the next page open tries again.
import type { ApiAnswer } from '../../../shared/api/api-answer'
import { useEffect, useRef } from 'react'
import { useQuery, useQueryClient } from '@tanstack/react-query'
import { hubApi, settingsIfMatch } from '../../../shared/api'
import { clearLegacyPlatformUpdateChoice, readLegacyPlatformUpdateChoice, type PlatformUpdateChoiceRecord } from './platform-update-fields'
import { queryKeys } from '../../../shared/api/query-keys'
import { ownsDeviceCopies } from '../../../shared/storage-scope'

type ChoiceAnswer = ApiAnswer<'getSettingsPlatformUpdate'>
// CONTRACT: the API keeps the choice as a JSON object of any members; readChoiceEnvelope checks it is a choice record.
export type PlatformUpdateChoiceEnvelope = Omit<ChoiceAnswer, 'settings'> & { settings: PlatformUpdateChoiceRecord | null }

const isStringList = (value: unknown): value is string[] => Array.isArray(value) && value.every(item => typeof item === 'string')
// A stored object that is not a choice record (another shape, a hand edit) reads as no choice: the dialog's defaults
// and this browser's earlier copy apply, and the next Kaydet writes a proper record over it.
export function readChoiceEnvelope(raw: ChoiceAnswer): PlatformUpdateChoiceEnvelope {
  const value = raw.settings
  const record = value && isStringList(value.fields) && isStringList(value.openGroups)
    && (value.knownFields === undefined || isStringList(value.knownFields)) && (value.knownGroups === undefined || isStringList(value.knownGroups))
    && (value.connectionIds === null || isStringList(value.connectionIds))
    ? {
      fields: value.fields,
      openGroups: value.openGroups,
      connectionIds: value.connectionIds,
      ...(value.knownFields === undefined ? {} : { knownFields: value.knownFields }),
      ...(value.knownGroups === undefined ? {} : { knownGroups: value.knownGroups })
    }
    : null
  return { version: raw.version, settings: record }
}
export const platformUpdateChoiceQueryKey = queryKeys.settings('platform-update')
const path = '/settings/platform-update'
const readChoice = async () => readChoiceEnvelope(await hubApi<ChoiceAnswer>(path))

// Only the account this browser's earlier copy belongs to reads it or clears it.
const earlierChoice = () => ownsDeviceCopies() ? readLegacyPlatformUpdateChoice() : null
const clearEarlierChoice = () => { if (ownsDeviceCopies()) clearLegacyPlatformUpdateChoice() }

export function usePlatformUpdateChoice() {
  const client = useQueryClient()
  const query = useQuery({ queryKey: platformUpdateChoiceQueryKey, queryFn: readChoice, staleTime: 60_000 })
  const migration = useRef<'idle' | 'running' | 'done'>('idle')
  const envelope = query.data

  useEffect(() => {
    if (!envelope || envelope.settings || migration.current !== 'idle') return
    const legacy = earlierChoice()
    if (!legacy) return
    migration.current = 'running'
    hubApi<ChoiceAnswer>(path, { method: 'PUT', headers: settingsIfMatch(envelope.version), body: JSON.stringify(legacy) }).then(readChoiceEnvelope)
      .then(saved => {
        client.setQueryData(platformUpdateChoiceQueryKey, saved)
        clearEarlierChoice()
      })
      .catch(() => { /* The local copy stays and keeps working here; the next page open tries again. */ })
      .finally(() => { migration.current = 'done' })
  }, [client, envelope])

  // The server's choice; while it has none, what this browser still holds from before.
  const record = envelope ? envelope.settings ?? earlierChoice() : null

  // Kaydet (and Gönder): over the version read (If-Match), so a choice saved meanwhile on another device is not
  // overwritten unseen; a refusal re-reads it and is reported by the caller.
  async function save(next: PlatformUpdateChoiceRecord) {
    const current = client.getQueryData<PlatformUpdateChoiceEnvelope>(platformUpdateChoiceQueryKey)
      ?? await client.fetchQuery({ queryKey: platformUpdateChoiceQueryKey, queryFn: readChoice })
    try {
      const saved = readChoiceEnvelope(await hubApi<ChoiceAnswer>(path, { method: 'PUT', headers: settingsIfMatch(current?.version), body: JSON.stringify(next) }))
      client.setQueryData(platformUpdateChoiceQueryKey, saved)
      // What this browser held from before is now superseded by the saved choice.
      clearEarlierChoice()
    } catch (error) {
      void client.invalidateQueries({ queryKey: platformUpdateChoiceQueryKey })
      throw error
    }
  }

  return { record, loaded: envelope !== undefined, failed: query.isError && envelope === undefined, save }
}
