import '../cm-glyph.css'
import { useId } from 'react'
import { formatDateTime } from '../../../shared/format-date'
import type { ConnectionCheckView } from '../../../shared/api/generated/api-types'
import { retryText } from './connection-opening'
import { connectionProblem, type ConnectionProblem } from './connection-problem'
import './connection-auth-alert.css'

type AuthAlertConnection = { lastErrorCode?: string | null; lastErrorAt?: string | null; lastTestedAt?: string | null; check?: ConnectionCheckView | null }

const presentations: Record<ConnectionProblem, { title: string; action: string; tone: 'danger' | 'warning' }> = {
  credentials: { title: 'Kimlik bilgileri reddedildi', action: 'Bilgileri kontrol edip kaydedin; panel kaydederken yeniden dener. Doğrulanana kadar bu bağlantının okumaları bekler.', tone: 'danger' },
  access: { title: 'Pazaryeri erişim izni vermiyor', action: 'Kimlik bilgileri kabul edildi ama bu hesabın gerekli izni yok. İzin açıldıktan sonra Bağlantıyı Test Et’e basın.', tone: 'danger' },
  gateway: { title: 'Pazaryeri istekleri geçici olarak engelliyor', action: 'Kimlik bilgileri geçerli. Okumalar kendiliğinden yeniden denenir; sürerse pazaryeri desteğine başvurun.', tone: 'warning' },
  capability: {
    title: 'Ürün ve sipariş okuması doğrulanamadı',
    action: 'Kimlik bilgileri kabul edildi ama son test ürün ve sipariş okumalarının ikisini birden doğrulayamadı. Bağlantıyı Test Et’e basın; sürerse pazaryerinde API yetkilerini kontrol edin.',
    tone: 'danger'
  },
  transient: { title: 'Pazaryeri son testte yanıt vermedi', action: 'Son test zaman aşımı, istek sınırı ya da pazaryeri kesintisi yüzünden tamamlanamadı. Biraz sonra Bağlantıyı Test Et’e basın.', tone: 'warning' },
  other: { title: 'Son bağlantı testi hatayla bitti', action: 'Bağlantıyı Test Et’e basarak yeniden deneyin; sürerse ayrıntı için Yönet’e bakın.', tone: 'warning' }
}

// A store that opens by itself with its first passed test (ConnectionView.check): what its owner corrects, and that nothing else is left to press.
const openingActions: Record<ConnectionProblem, string> = {
  credentials: 'Bilgileri kontrol edip yeniden kaydedin; doğruysa mağaza kendiliğinden açılır.',
  access: 'Kimlik bilgileri kabul edildi ama bu hesabın gerekli izni yok. İzin verilince mağaza kendiliğinden açılır.',
  gateway: 'Mağaza bu yüzden henüz açılmadı.',
  capability: 'Kimlik bilgileri kabul edildi ama ürün ve sipariş okumaları doğrulanamadı. Pazaryerinde API yetkilerini kontrol edip Bağlantıyı Test Et’e basın.',
  transient: 'Mağaza bu yüzden henüz açılmadı.',
  other: 'Mağaza henüz açılmadı. Bağlantıyı Test Et’e basarak yeniden deneyin.'
}

function presentationOf(item: AuthAlertConnection, problem: ConnectionProblem) {
  const presentation = presentations[problem]
  if (!item.check) return presentation
  return { ...presentation, action: [item.check.fields.length ? openingActions.credentials : openingActions[problem], retryText(item.check)].filter(Boolean).join(' ') }
}

/** The card's flow warning: enabled flows late past their window after a success, or partly failing. */
export type ConnectionFlowAttention = { count: number }

/**
 * What a card says about a connection whose last test left a code,
 * else about flows that need attention; null when there is nothing to report.
 */
export function connectionAuthSummary(item: AuthAlertConnection, flows?: ConnectionFlowAttention | null) {
  const problem = connectionProblem(item.lastErrorCode)
  if (!problem) return flows && flows.count > 0
    ? { title: 'Akışlar dikkat istiyor', action: `${flows.count} akış gecikti, hata veriyor ya da kararınızı bekliyor. Ayrıntı için Yönet → Genel Bakış → Dikkat İsteyenler’e bakın.`, tone: 'warning' as const, meta: null }
    : null
  const seenAt = item.lastErrorAt ?? item.lastTestedAt
  const presentation = presentationOf(item, problem)
  return { title: presentation.title, action: presentation.action, tone: presentation.tone, meta: `${seenAt ? `Son görülme: ${formatDateTime(seenAt)}` : 'Zamanı bilinmiyor'}, Kod: ${item.lastErrorCode}` }
}

/**
 * The card's state badge for a connection with a problem: "Hata" (or "Uyarı"), with the reason on hover or focus, so
 * the card keeps the same height as its neighbours instead of growing a warning box.
 */
export function ConnectionAuthBadge({ item, flows }: { item: AuthAlertConnection; flows?: ConnectionFlowAttention | null }) {
  const tipId = `connection-auth-tip${useId()}`
  const summary = connectionAuthSummary(item, flows)
  if (!summary) return null
  const label = summary.tone === 'danger' ? 'Hata' : 'Uyarı'
  // The same chip as "Pasif" / "Bağlı ve aktif"; focusable so a keyboard can read the reason too.
  // eslint-disable-next-line jsx-a11y/no-noninteractive-tabindex -- tooltip trigger
  return <span className={`reference-connection-state connection-auth-badge is-${summary.tone}`} tabIndex={0} aria-describedby={tipId}>
    <AuthStateGlyph />{label}
    <span className="connection-auth-tip" role="tooltip" id={tipId}>
      <b>{summary.title}</b>
      {summary.action}
      {summary.meta && <small>{summary.meta}</small>}
    </span>
  </span>
}

// Drawn like the Pasif / Bağlı ve aktif marks (MappingStateGlyph): a filled disc with an exclamation.
function AuthStateGlyph() {
  return <svg className="cm-glyph"
    viewBox="0 0 16 16"
    aria-hidden="true">
    <circle cx="8" cy="8" r="7" fill="currentColor" />
    <path d="M8 4.6v4.1" stroke="var(--rv-color-surface)" strokeWidth="1.7" strokeLinecap="round" />
    <circle cx="8" cy="11.3" r="1" fill="var(--rv-color-surface)" />
  </svg>
}

/** The settings warning for the code the last test left (refused credentials or access, and any other), with when it was last seen. */
export function ConnectionAuthAlert({ item, detail, onTest, testing = false, compact = false, write = 'setting' }: {
  item: AuthAlertConnection; detail?: string | null; onTest?: () => void; testing?: boolean; compact?: boolean; write?: true | 'setting'
}) {
  const problem = connectionProblem(item.lastErrorCode)
  if (!problem) return null
  const seenAt = item.lastErrorAt ?? item.lastTestedAt
  const testButton = onTest && <button data-write={write} type="button" className="secondary connection-auth-alert-test" onClick={onTest} disabled={testing}>{testing ? 'Test Ediliyor…' : 'Bağlantıyı Test Et'}</button>
  const presentation = presentationOf(item, problem)
  // The platform's own hint is shown when it says more than the bare error code.
  const hint = detail && detail !== item.lastErrorCode ? detail : null
  return <div className={`connection-auth-alert is-${presentation.tone}${compact ? ' is-compact' : ''}`} role="alert">
    <div>
      <strong>{presentation.title}</strong>
      <p>{presentation.action}</p>
      {!compact && hint && <p className="connection-auth-alert-hint">{hint}</p>}
      <small>{seenAt ? `Son görülme: ${formatDateTime(seenAt)}` : 'Zamanı bilinmiyor'}, Kod: {item.lastErrorCode}</small>
    </div>
    {testButton}
  </div>
}
