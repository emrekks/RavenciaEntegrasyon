import type { ApiAnswer } from '../../shared/api/api-answer'
import { connectionProblem } from '../marketplace/integrations/connection-auth-alert'
import type { SettingsGlyphState } from '../settings/settings-ui'

// supportEnabled: whether a firm's panel may be opened from here (an older server does not say so).
export type TenantList = ApiAnswer<'getPlatformTenants'> & { supportEnabled?: boolean }
export type TenantRow = TenantList['items'][number]
export type TenantDetail = ApiAnswer<'getPlatformTenantsById'>
export type TenantOwner = TenantDetail['owners'][number]
/** The new owner's one-time password, or null when the e-mail had an account and was invited. */
export type OwnerGiven = ApiAnswer<'postPlatformTenants'>

// PlatformTenantStates.
// A closed one that is to be deleted for good stays closed; only its row and its history are left at the end.
export const isClosed = (state: string) => ['CLOSED', 'DELETION_WAITS', 'DELETING', 'DELETED'].includes(state)

export function tenantState(row: Pick<TenantRow, 'state' | 'failingStores'>): { label: string; tone: '' | ' is-ok' | ' is-warn' | ' is-bad'; glyph: SettingsGlyphState; hint?: string } {
  if (row.state === 'CLOSED') return { label: 'Kapalı', tone: '', glyph: 'none', hint: 'Kimse giremez, hiçbir işi çalışmaz.' }
  if (row.state === 'DELETION_WAITS') return { label: 'Silinmeyi Bekliyor', tone: ' is-warn', glyph: 'pending', hint: 'Kapanıştan sonraki ilk yedek doğrulanınca silinir; o ana kadar vazgeçebilirsiniz.' }
  if (row.state === 'DELETING') return { label: 'Siliniyor', tone: ' is-bad', glyph: 'pending', hint: 'Kayıtları, dosyaları ve kullanıcıları siliniyor.' }
  if (row.state === 'DELETED') return { label: 'Silindi', tone: '', glyph: 'none', hint: 'Kayıtları, dosyaları ve kullanıcıları silindi; adı ve işlem geçmişi kaldı.' }
  if (row.state === 'READING_ORDERS') return { label: 'Siparişler Okunuyor', tone: ' is-warn', glyph: 'pending', hint: 'Yeni açıldı. Mağazalarının siparişleri okununca stok, fiyat ve ürün gönderimi başlar.' }
  if (row.failingStores > 0) return { label: 'Sorunlu', tone: ' is-bad', glyph: 'bad', hint: `${row.failingStores} mağazanın bağlantısı ya da sipariş okuması hata veriyor.` }
  return { label: 'Açık', tone: ' is-ok', glyph: 'done' }
}

type RoomMeasure = TenantList['room']['measures'][number]
// InstallationRoomPolicy's codes: past a limit no new workspace is opened.
const roomLabels: Record<string, string> = { DISK: 'Sunucu Diski', BACKUP: 'Yedek Alanı', QUEUE: 'Kuyruk Beklemesi', CONNECTIONS: 'Veritabanı Bağlantısı' }
export const roomLabel = (code: string) => roomLabels[code] ?? code
/** "%41,2", or "0,1 sn" for the queue's wait. */
export function roomFigure(code: string, value: number) {
  const figure = value.toLocaleString('tr-TR', { maximumFractionDigits: 1 })
  return code === 'QUEUE' ? `${figure} sn` : `%${figure}`
}
export const roomValue = (measure: RoomMeasure) => measure.value == null ? 'Okunamadı' : roomFigure(measure.code, measure.value)

// TenantLifecycleService.PlatformActions; an unknown one is shown as it came.
const eventLabels: Record<string, string> = {
  TENANT_OPENED: 'Açıldı', TENANT_CLOSED: 'Kapatıldı', TENANT_REOPENED: 'Yeniden Açıldı', TENANT_RENAMED: 'Adı Değişti', TENANT_PACKAGE_SET: 'Paket Değişti',
  TENANT_OWNER_SET: 'Sahip Atandı', TENANT_OWNER_PASSWORD_RESET: 'Sahip Parolası Sıfırlandı', TENANT_OWNER_MFA_RESET: 'Sahibin Doğrulaması Sıfırlandı',
  TENANT_EXPORTED: 'Verisi İndirildi', TENANT_DELETION_REQUESTED: 'Kalıcı Silme İstendi', TENANT_DELETION_CANCELLED: 'Kalıcı Silmeden Vazgeçildi',
  TENANT_WEBHOOKS_LEFT: 'Pazaryerinde Bildirimi Kalan Mağazalar', TENANT_DELETED: 'Kalıcı Olarak Silindi', PLATFORM_CONTACT_CHANGED: 'İletişim Bilgisi Değişti'
}
export const eventLabel = (action: string) => eventLabels[action] ?? action

/** What an error code means in the panel's words, or null for one without a plain name (the code is shown then). */
export function errorLabel(code: string): string | null {
  if (code === 'OTHER') return 'Diğer'
  const problem = connectionProblem(code)
  return problem === 'credentials' ? 'Kimlik bilgileri reddedildi' : problem === 'access' ? 'Pazaryeri erişim izni vermiyor'
    : problem === 'gateway' ? 'Pazaryeri istekleri engelliyor' : problem === 'transient' ? 'Pazaryeri yanıt vermedi' : null
}

/** A short name made from the company's: "Ada Moda Tekstil" gives "ada-moda-tekstil". The server takes a-z, digits and single dashes between them. */
export function shortNameFrom(displayName: string) {
  const letters: Record<string, string> = { ı: 'i', ş: 's', ğ: 'g', ü: 'u', ö: 'o', ç: 'c' }
  return displayName.trim().toLocaleLowerCase('tr-TR').replace(/[ışğüöç]/g, letter => letters[letter]).normalize('NFD').replace(/[̀-ͯ]/g, '')
    .replace(/[^a-z0-9]+/g, '-').slice(0, 40).replace(/^-+|-+$/g, '')
}
export const isShortName = (value: string) => value.length >= 3 && value.length <= 40 && /^[a-z0-9]+(-[a-z0-9]+)*$/.test(value)
