import { settingWrite } from '../../../shared/support-view'
import type { ApiAnswer } from '../../../shared/api/api-answer'
import { useId, useState } from 'react'
import { cadenceChoices, cadenceNote, cadenceShortText, idleRuleText, type SyncCadence } from './integration-helpers'
import { TitleHint } from '../../../shared/components'
import { RrModal } from '../../../shared/ui/rr-components'
import { syncIntervalText, syncPolicyIntervalChoices } from '../marketplace-platform-support'
import { SyncPolicyStalledAlert } from '../sync-policy-stalled-alert'
import { DateText } from '../shared'
import { useIsHostWorkspace } from '../../host-workspace'
import { PanelSelect } from '../../../shared/PanelSelect'

export type SyncPolicy = Omit<ApiAnswer<'getConnectionsByIdSyncPolicies'>[number], 'cadence'> & { cadence: SyncCadence | null }
type SyncPolicyEditorModalProps = {
  policy: SyncPolicy
  platformCode: string
  label: string
  intervals: Array<[number, string]>
  overlaps: Array<[number, string]>
  healthHelp: string
  purpose: string
  externalWriteBlocked: boolean
  saving: boolean
  running: boolean
  onClose: () => void
  onSave: (values: { intervalSeconds: number; overlapSeconds: number; enabled: boolean; idleBackoffEnabled?: boolean; idleIntervalSeconds?: number }) => void
  onRunNow: () => void
}
export function SyncPolicyEditorModal({ policy, platformCode, label, intervals, overlaps, healthHelp, purpose, externalWriteBlocked, saving, running, onClose, onSave, onRunNow }: SyncPolicyEditorModalProps) {
  // A read flow offers only the cadences its marketplace's quotas allow (SyncCadencePolicy on the server).
  const cadence = policy.cadence ?? null
  const availableIntervals = cadence ? cadenceChoices(intervals, cadence.minimumIntervalSeconds, cadence.maximumIntervalSeconds, policy.intervalSeconds) : syncPolicyIntervalChoices(intervals, policy.requiresExternalWrites === true)
  const minimumInterval = policy.requiresExternalWrites === true ? 0 : 30
  const [intervalSeconds, setIntervalSeconds] = useState(Math.max(minimumInterval, policy.intervalSeconds))
  const [idleEnabled, setIdleEnabled] = useState(cadence?.idleBackoffEnabled ?? true)
  const [idleSeconds, setIdleSeconds] = useState(cadence?.idleIntervalSeconds ?? 0)
  const idleChoices = cadence?.idleKind ? cadenceChoices(intervals, intervalSeconds, cadence.maximumIntervalSeconds, Math.max(idleSeconds, intervalSeconds)) : []
  const idleValue = Math.max(idleSeconds, intervalSeconds)
  const [overlapSeconds, setOverlapSeconds] = useState(policy.overlapSeconds)
  const [enabled, setEnabled] = useState(policy.enabled)
  // The installation's administrator gives every other workspace its pace (ConnectionSyncPolicies.CadenceLockedCode): here it is only shown.
  const isHost = useIsHostWorkspace()
  const paceShown = policy.resourceType !== 'LISTING_VERIFY'
  const effectiveEnabled = enabled && !externalWriteBlocked
  const write = settingWrite(policy.resourceType === 'ORDER_INVOICE_RECONCILIATION')
  const number = (value: number | undefined) => (value ?? 0).toLocaleString('tr-TR')
  // A value the server did not send is unknown: it reads "Henüz yok", never 0.
  const emptyCell = <dd className="is-empty">Henüz yok</dd>
  const dateCell = (value: string | null | undefined) => value ? <dd><DateText value={value} /></dd> : emptyCell
  const countCell = (value: number | null | undefined, unit = '') => value == null ? emptyCell : <dd>{number(value)}{unit}</dd>
  const pairCell = (first: number | null | undefined, second: number | null | undefined) => first == null && second == null ? emptyCell : <dd>{first == null ? '—' : number(first)} / {second == null ? '—' : number(second)}</dd>
  // A flow that has never run has no measurement; a connection without open, held or dead jobs has an empty queue.
  const measured = policy.lastAttemptAt != null || policy.lastSuccessAt != null
  // The footer sits outside the form (RrModal draws it), so Ayarı Kaydet names the form it submits.
  const formId = useId()
  const backlogEmpty = policy.connectionBacklogCount === 0 && policy.connectionManualReviewCount === 0 && policy.connectionDeadJobCount24h === 0
  const recoveryGapLabel = ({ OK: 'Normal', WARNING: 'Uyarı', CRITICAL: 'Kritik', UNKNOWN: 'Bilinmiyor' } as Record<string, string>)[policy.recoveryGapStatus ?? 'UNKNOWN'] ?? 'Bilinmiyor'
  const cursorProgressLabel = (
    { UNKNOWN: 'Henüz ölçülemedi', NO_DATA: 'Bu kontrolde yeni kayıt yok', CURRENT: 'İmleç ilerliyor', STALLED: 'Kayıt geliyor, imleç ilerlemedi' } as Record<string,
    string>
  )[
    policy.cursorProgressStatus ?? 'UNKNOWN'
  ] ?? 'Henüz ölçülemedi'
  const cursorStalled = policy.cursorProgressStatus?.trim().toUpperCase() === 'STALLED'
  return <RrModal title={label} hint={purpose || undefined} label={`${label} ayarları`} size="md" flush locked={saving} modalClass="sync-policy-modal sp-sade" onClose={onClose}
    foot={
      <>
        <button data-write type="button"
          className="rr-btn sync-policy-run-now"
          disabled={
          running || externalWriteBlocked
        }
          title={
          externalWriteBlocked ? 'Pazaryerine yazma kapalı.' : 'Akışı beklemeden şimdi çalıştırır.'
        }
          onClick={
          onRunNow
        }>
          {running ? 'Başlatılıyor…' : 'Şimdi Çalıştır'}
        </button>
        <span className="rr-note" />
        <button type="button" className="rr-btn" onClick={onClose}>Vazgeç</button>
        <button data-write={write} type="submit" form={formId} className="rr-btn rr-primary" disabled={saving || externalWriteBlocked}>{saving ? 'Kaydediliyor…' : 'Ayarı Kaydet'}</button>
      </>
    }>
    <form id={
      formId
    }
      className="sync-policy-modal-form"
      onSubmit={
      event => { event.preventDefault(); onSave(!isHost ? { intervalSeconds: policy.intervalSeconds, overlapSeconds: policy.overlapSeconds, enabled }
        : { intervalSeconds, overlapSeconds, enabled, ...(cadence?.idleKind ? { idleBackoffEnabled: idleEnabled, idleIntervalSeconds: idleValue !== cadence.idleIntervalSeconds ? idleValue : undefined } : {}) }) }
    }>
      <div className="sync-policy-modal-body">
        <label className="sync-policy-modal-state cs-switch-row">
          <span><strong>Otomatik Çalışma</strong><small>{externalWriteBlocked ? 'Dış yazma kapalı olduğu için bu akış çalıştırılmaz.' : healthHelp}</small></span>
          <em className="cs-switch-state">{effectiveEnabled ? 'Açık' : 'Kapalı'}</em>
          <input data-write={write} type="checkbox" role="switch" className="cs-switch" checked={effectiveEnabled} onChange={event => setEnabled(event.target.checked)} disabled={externalWriteBlocked} />
        </label>
        {/* Yayın Kontrolü runs once a night in its own window (ListingVerificationPolicy): neither setting would change it. */}
        {isHost && paceShown && <div className="sync-policy-modal-fields">
          <label htmlFor="sync-policy-interval">
            <span>Kontrol Sıklığı</span>
            <PanelSelect id="sync-policy-interval"
              ariaLabel="Kontrol Sıklığı"
              value={
              String(intervalSeconds)
            }
              onChange={
              next => setIntervalSeconds(Number(next))
            }
              disabled={
              externalWriteBlocked
            }
              options={
              [
                ...(!availableIntervals.some(([value]) => value === intervalSeconds) ? [{ value: String(intervalSeconds), label: syncIntervalText(intervalSeconds) }] : []),
                ...availableIntervals.map(([value, optionLabel]) => ({ value: String(value), label: optionLabel }))
              ]
            } />
          </label>
          <label htmlFor="sync-policy-overlap">
            <span>Tekrar Payı</span>
            <PanelSelect id="sync-policy-overlap"
              ariaLabel="Tekrar Payı"
              value={
              String(overlapSeconds)
            }
              onChange={
              next => setOverlapSeconds(Number(next))
            }
              disabled={
              externalWriteBlocked
            }
              options={
              [
                ...(!overlaps.some(([value]) => value === overlapSeconds) ? [{ value: String(overlapSeconds), label: `${Math.round(overlapSeconds / 60)} Dakika` }] : []),
                ...overlaps.map(([value, optionLabel]) => ({ value: String(value), label: optionLabel }))
              ]
            } />
          </label>
        </div>}
        {
          cadence && <p className="sync-policy-modal-cadence">
            <strong>{cadence.heldReason ? `Şu an çalışmıyor (${cadence.heldReason}).` : `Şu an ${cadenceShortText(cadence.effectiveIntervalSeconds)} arayla çalışıyor${cadenceNote(cadence) ? `, ${cadenceNote(cadence)}` : ''}.`}</strong>
            {isHost && <span>Seçilebilen aralık {cadenceShortText(cadence.minimumIntervalSeconds)} – {cadenceShortText(cadence.maximumIntervalSeconds)}; varsayılan {cadenceShortText(cadence.defaultIntervalSeconds)}. {cadence.basis}
              {policy.jitterSeconds > 0 ? ` Yük dağılsın diye bu bağlantının çalışma anı sabit bir payla, en çok ${cadenceShortText(policy.jitterSeconds)} kaydırılır.` : ""}
            </span>}
          </p>
        }
        {!isHost && paceShown && <p className="sync-policy-modal-cadence">{!cadence && <strong>Kontrol sıklığı: {syncIntervalText(policy.intervalSeconds)}.</strong>}<span>Sıklığı yazılımın yöneticisi belirler.</span></p>}
        {
          isHost && cadence?.idleKind && <div className="sync-policy-modal-idle">
            <label className="sync-policy-modal-state cs-switch-row">
              <span><strong>Seyrekleşme<TitleHint label="Seyrekleşme">{idleRuleText(cadence.idleKind, platformCode)}</TitleHint></strong></span>
              <em className="cs-switch-state">{idleEnabled ? 'Açık' : 'Kapalı'}</em>
              <input data-write={write} type="checkbox" role="switch" className="cs-switch" checked={idleEnabled} onChange={event => setIdleEnabled(event.target.checked)} disabled={externalWriteBlocked} />
            </label>
            <div className="sync-policy-modal-fields">
              <label htmlFor="sync-policy-idle">
                <span>Seyrek Sıklık</span>
                <PanelSelect id="sync-policy-idle"
                  ariaLabel="Seyrek Sıklık"
                  value={
                  String(idleValue)
                }
                  onChange={
                  next => setIdleSeconds(Number(next))
                }
                  disabled={
                  externalWriteBlocked || !idleEnabled
                }
                  options={
                  idleChoices.map(([value, optionLabel]) => ({ value: String(value), label: optionLabel }))
                } />
              </label>
            </div>
            {cadence.defaultIdleIntervalSeconds != null && <p className="sync-policy-modal-cadence"><span>Varsayılan seyrek sıklık {cadenceShortText(cadence.defaultIdleIntervalSeconds)}.</span></p>}
          </div>
        }
        {cursorStalled && <SyncPolicyStalledAlert cursorStagnantSince={policy.cursorStagnantSince} lastCursorAdvancedAt={policy.lastCursorAdvancedAt} />}
        <section className="sync-policy-modal-telemetry"
          aria-label="Senkronizasyon ölçümleri">
          <h3>Son Senkronizasyon Ölçümü</h3>
          {
            measured ? <dl>
              <div><dt>Son Deneme</dt>{dateCell(policy.lastAttemptAt)}</div>
              <div><dt>Son Başarılı</dt>{dateCell(policy.lastSuccessAt)}</div>
              <div><dt>Son İmleç İlerlemesi</dt>{dateCell(policy.lastCursorAdvancedAt)}</div>
              <div><dt>Durgunluk Takibi Başlangıcı</dt>{dateCell(policy.cursorStagnantSince)}</div>
              <div><dt>İmleç Durumu</dt><dd>{cursorProgressLabel}</dd></div>
              <div><dt>Süre</dt>{countCell(policy.lastDurationMs, ' ms')}</div>
              <div><dt>Ardışık Hata</dt>{countCell(policy.consecutiveFailureCount)}</div>
              <div><dt>API İsteği</dt>{countCell(policy.lastRequestCount)}</div>
              <div><dt>Alınan / Değişen</dt>{pairCell(policy.lastReceivedCount, policy.lastChangedCount)}</div>
              <div><dt>Eklenen / Güncellenen</dt>{pairCell(policy.lastInsertedCount, policy.lastUpdatedCount)}</div>
              <div><dt>Atlanan / Hatalı</dt>{pairCell(policy.lastSkippedCount, policy.lastFailedCount)}</div>
              <div><dt>Tekrar / HTTP 429</dt>{pairCell(policy.lastRetryCount, policy.lastRateLimitCount)}</div>
              <div>
                <dt>Kurtarma Aralığı</dt>
                <dd className={recoveryGapLabel === 'Bilinmiyor' ? 'is-empty' : undefined}>{recoveryGapLabel}{policy.recoveryGapDays == null ? '' : `, ${number(Math.round(policy.recoveryGapDays * 10) / 10)} gün`}</dd>
              </div>
            </dl> : <p className="cs-empty">Henüz ölçüm yok; akış ilk kez çalıştığında son çalışmanın süresi, istek ve kayıt sayıları burada görünür.</p>
          }
        </section>
        <section className="sync-policy-modal-telemetry sync-policy-modal-backlog"
          aria-label="Bağlantı kuyruğu">
          <h3>Bağlantı Kuyruğu: Tüm Akışlar</h3>
          {
            backlogEmpty ? <p className="cs-empty">Kuyrukta iş yok; inceleme bekleyen ve son 24 saatte deneme limiti dolan iş de yok.</p> : <dl>
              <div><dt>Açık Kuyruk İşi</dt>{countCell(policy.connectionBacklogCount)}</div>
              <div><dt>En Eski Açık İş</dt>{dateCell(policy.connectionOldestBacklogAt)}</div>
              <div><dt>İnceleme Bekliyor</dt>{countCell(policy.connectionManualReviewCount)}</div>
              <div><dt>Son 24 Saatte Deneme Limiti Dolan</dt>{countCell(policy.connectionDeadJobCount24h)}</div>
            </dl>
          }
        </section>
      </div>
    </form>
  </RrModal>
}
