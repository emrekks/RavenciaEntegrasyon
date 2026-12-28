import type { WritePermissionLineView } from '../../../shared/api/generated/api-types'

// What the write diagnosis (ARC-012) holds that no other place of the screen shows: a server setting, a missing credential,
// a write right the marketplace never confirmed. A switch, a flow or a schedule the owner set, a paused control and a
// passive connection are named where they are set, so they are no news here.
const everything: Record<string, string> = {
  GLOBAL_WRITES_OFF: 'sunucudaki genel gönderim anahtarı kapalı.',
  CREDENTIAL_MISSING: 'mağazanın kayıtlı API bilgisi yok. Mağaza ve Kimlik bölümünden kaydet.',
  TRENDYOL_SETTINGS_INVALID: 'bağlantı bilgileri eksik. Mağaza ve Kimlik bölümünü kontrol et.',
  HEPSIBURADA_AUTHENTICATION_UNVERIFIED: 'sunucudaki Hepsiburada giriş ayarı doğru değil.'
}
// The switches above already say "Bağlantı testi gerekli" for the other rights.
const rightsShownNowhereElse = ['publication', 'invoice-link']

export function writeHoldMessages(lines: WritePermissionLineView[]): string[] {
  const messages = new Set<string>()
  for (const line of lines) {
    if (line.state !== 'CLOSED') continue
    for (const { code } of line.reasons) {
      if (everything[code]) messages.add(`Gönderim durdu: ${everything[code]}`)
      else if (code === 'INVOICE_DELIVERY_WRITES_OFF') messages.add('Fatura linkleri gitmiyor: sunucudaki fatura iletme anahtarı kapalı.')
      else if (code === 'CAPABILITY_NOT_VERIFIED' && rightsShownNowhereElse.includes(line.key)) messages.add(`${line.label} gitmiyor: pazaryerinin yazma izni doğrulanmadı. Bağlantıyı Test Et’e bas.`)
      else if (code.startsWith('GATE_CLOSED_')) messages.add(`${line.label} gitmiyor: panel nedenini bulamadı.`)
    }
  }
  return [...messages]
}
