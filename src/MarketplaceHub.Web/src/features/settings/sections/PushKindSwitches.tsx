import { useMutation, useQueryClient } from '@tanstack/react-query'
import { hubApi } from '../../../shared/api'
import type { PushKindsRequest } from '../../../shared/api/generated/api-types'
import { queryKeys } from '../../../shared/api/query-keys'
import { SettingsError, SettingsSwitch } from '../settings-ui'
import { pushMessageOf, type PushSettings } from './push-settings'

/** The switches of the kinds given: Ayarlar › Telefon Bildirimleri, and the administrator's one on Admin Paneli › Bildirimler. A save names its own kind only. */
export function PushKindSwitches({ kinds }: { kinds: PushSettings['kinds'] }) {
  const client = useQueryClient()
  const save = useMutation({
    mutationFn: ({ kind, enabled }: { kind: string; enabled: boolean }) => hubApi<PushSettings>('/notifications/push/kinds', { method: 'PUT', body: JSON.stringify({ kinds: { [kind]: enabled } } satisfies PushKindsRequest) }),
    onSuccess: next => client.setQueryData(queryKeys.pushSettings(), next)
  })
  // The switch being saved shows its new value until the server answers; an error lets the old one show again.
  const saving = save.isPending ? save.variables : null
  return <>
    <div className={kinds.length > 1 ? 'ss-pair' : undefined}>{kinds.map(item => {
      const own = saving?.kind === item.kind
      return <SettingsSwitch key={item.kind} label={item.label} checked={own ? saving.enabled : item.enabled} disabled={saving !== null && !own} onChange={enabled => { if (!saving) save.mutate({ kind: item.kind, enabled }) }} />
    })}</div>
    {save.error && <SettingsError>{pushMessageOf(save.error, 'Bildirim türü kaydedilemedi.')}</SettingsError>}
  </>
}
