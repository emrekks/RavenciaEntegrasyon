import { ApiRequestError, hubApi, isSignedOutProblem } from '../../../shared/api'
import type { ApiAnswer } from '../../../shared/api/api-answer'
import { queryKeys } from '../../../shared/api/query-keys'
import { PushRegistrationError } from '../../../shared/native-push'

/** configured: the server can send notifications at all. */
export type PushSettings = ApiAnswer<'getNotificationsPush'>
/** The administrator's kind (PushKinds.PlatformAlerts); its switch stands on Admin Paneli › Bildirimler. */
export const adminPushKind = 'PLATFORM_ALERTS'
export const pushNotConfigured = 'Telefon bildirimleri bu kurulumda henüz açılmadı.'
export const pushFromIphone = 'Bildirimler iPhone uygulamasından açılır.'

export const pushSettingsQuery = { queryKey: queryKeys.pushSettings(), queryFn: ({ signal }: { signal: AbortSignal }) => hubApi<PushSettings>('/notifications/push', { signal }) }

/** The server's sentence or the panel's own; a dropped connection or the phone says why in English, so the fallback stands in. An ended session says nothing here: hubApi has opened the sign-in window. */
export function pushMessageOf(reason: unknown, fallback: string) {
  if (reason instanceof ApiRequestError && isSignedOutProblem(reason.status, reason.code)) return ''
  return (reason instanceof ApiRequestError || reason instanceof PushRegistrationError) && reason.message ? reason.message : fallback
}
