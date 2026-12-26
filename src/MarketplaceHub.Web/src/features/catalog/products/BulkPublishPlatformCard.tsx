import { useRef, useState } from 'react'
import { createPortal } from 'react-dom'
import { UiIcon } from '../../../shared/components'
import { platformLogoClass, platformLogoSource } from '../../../shared/platform-logos'
import type { MarketplaceConnection } from '../shared'
import { nothingToSend, type BulkConnectionReadiness } from './bulk-publish-readiness'
import { bulkPublishPlatformName, type BulkPublishModelTooltip, type BulkPublishStatusSummary } from './bulk-publish-status'
import { MissingValueMappingDialog } from '../MissingValueMappingDialog'
import { PublishIssueBadge } from '../PublishIssueBadge'
import { publishPopoverBounds } from '../publish-popover-placement'
import type { PublicationValueMappingFix } from '../publication-attribute-readiness'
import { BulkWarningFix } from './BulkWarningFix'
import { warningPlaces, type WarningPlace } from './bulk-warning-places'
import { leftOutCount, leftOutCountText, leftOutReasons } from '../publication-left-out-variants'
import { serverGapTitle } from '../publication-server-readiness'

// The card's frame and place, as on a product's own publish popup: not yet published first, then refused, in
// progress, and live (all selected records on it) last.
export function bulkPublishCardState(summary: BulkPublishStatusSummary | null): 'unpublished' | 'error' | 'working' | 'live' {
  if (!summary) return 'unpublished'
  if (summary.allLive || summary.tone === 'success') return 'live'
  if (summary.tone === 'danger') return 'error'
  if (summary.tone === 'info' || summary.tone === 'warning') return 'working'
  return 'unpublished'
}

// The value mappings the store's records lack, one group per marketplace category (the fix window maps one category's
// values and shares them with the connection's other categories).
function fixGroups(readiness: BulkConnectionReadiness | null) {
  const groups = new Map<string, Map<string, PublicationValueMappingFix>>()
  for (const entry of readiness?.entries ?? []) {
    if (entry.skipped || !entry.categoryScope || !entry.fixes.length) continue
    const fixes = groups.get(entry.categoryScope) ?? new Map<string, PublicationValueMappingFix>()
    for (const fix of entry.fixes) fixes.set(`${fix.externalAttributeId}:${fix.localValueId}`, fix)
    groups.set(entry.categoryScope, fixes)
  }
  return [...groups.entries()].map(([categoryScope, fixes]) => ({ categoryScope, fixes: [...fixes.values()] }))
}

// The optional warnings of the store's records, each once, with how many records have it.
function warningRows(readiness: BulkConnectionReadiness | null) {
  const rows = new Map<string, { attribute: string; detail: string; fixable: boolean; scope?: string; products: number }>()
  for (const entry of readiness?.entries ?? []) {
    if (entry.skipped) continue
    for (const warning of entry.warnings ?? []) {
      const key = `${warning.attribute}:${warning.detail}`
      const row = rows.get(key) ?? { ...warning, scope: entry.categoryScope, products: 0 }
      row.products += 1
      rows.set(key, row)
    }
  }
  const several = Boolean(readiness && readiness.entries.length - readiness.skippedCount > 1)
  return [...rows.entries()].map(([key, row]) => ({ key, title: row.attribute, detail: several ? `${row.detail} (${row.products} ürün)` : row.detail, fixable: row.fixable, scope: row.scope }))
}

// Only a store with neither a field window nor value lists is sent to the mappings page.
const mappingsPage = '/mappings/categories'

function cardSubtitle({ settling, allLive, nothing, allCut, blocked, unread, leftOut, selected }: { settling: boolean; allLive: boolean; nothing: boolean; allCut: boolean; blocked: number; unread: number; leftOut: number; selected: boolean }) {
  if (settling) return 'Yayın hazırlığı kontrol ediliyor'
  if (allLive) return 'Seçili kayıtların tümü zaten yayında'
  if (nothing && blocked) return 'Zorunlu eksikler giderilmeden seçilemez'
  if (nothing && unread) return 'Durum okunmadan seçilemez, yeniden deneyin'
  if (allCut) return 'Bağlantısı koparıldı, gönderilmez'
  if (nothing) return 'Gönderilecek yeni varyant yok'
  if (blocked + unread) return selected ? 'Yayın için seçildi, yalnız hazır olanlar gönderilir' : 'Yalnız hazır olanlar gönderilir'
  return `${selected ? 'Yayın için seçildi' : 'Yayın için seçilmedi'}${leftOut ? `, ${leftOutCountText(leftOut)}` : ''}`
}

// One store of the bulk publish window. Its red "N üründe zorunlu eksik" opens "Eksikleri Gider" on this store; the yellow badge
// keeps listing the optional attributes that would go without a value. Records that could not be read are said to be that ("Durum
// Okunamadı"), apart from the gaps, with a way to read them again; they are not sent.
export function BulkPublishPlatformCard({ connection, summary, modelTip, readiness, selected, locked, onToggle, onShowGaps, onRetryUnread, onMappingsSaved }: {
  connection: MarketplaceConnection
  summary: BulkPublishStatusSummary | null
  modelTip: BulkPublishModelTooltip | null
  // The editor's checks on the selected records; null while they run (the card is masked until then).
  readiness: BulkConnectionReadiness | null
  selected: boolean
  locked: boolean
  onToggle: () => void
  onShowGaps: () => void
  onRetryUnread: (productIds: string[]) => void
  onMappingsSaved: () => void
}) {
  const logo = platformLogoSource(connection.platformCode)
  const platformName = bulkPublishPlatformName(connection.platformCode)
  const storeName = connection.displayName || connection.externalStoreId || platformName
  const settling = readiness === null
  const blocked = readiness?.blocked ?? []
  const unread = readiness?.unread ?? []
  const checkedCount = (readiness?.entries.length ?? 0) - (readiness?.skippedCount ?? 0)
  const allLive = Boolean(summary?.allLive) && !selected
  const nothing = nothingToSend(readiness)
  const cutCount = readiness?.entries.filter(entry => entry.cut).length ?? 0
  const allCut = cutCount > 0 && cutCount === readiness?.entries.length
  const there = (readiness?.skippedCount ?? 0) - cutCount
  // The variants the send goes without, by reason: each is put right in "Eksikleri Gider", under its own heading there.
  const leftOutGaps = (readiness?.entries ?? []).flatMap(entry => entry.leftOutVariants ?? [])
  const leftOutVariants = leftOutCount(leftOutGaps)
  const leftOut = leftOutVariants ? {
    heading: leftOutCountText(leftOutVariants),
    rows: leftOutReasons(leftOutGaps).map(({ key, gap, text }) => ({ key, title: serverGapTitle(gap), detail: text, onRun: onShowGaps, leaves: true }))
  } : undefined
  const statusId = `bulk-publish-status-${connection.id}`
  const [fixScope, setFixScope] = useState<string | null>(null)
  const warnings = warningRows(readiness)
  // The pressed warning and its categories as they were then: the window over this one keeps its list while the store is checked again.
  const [warningFix, setWarningFix] = useState<{ attribute: string; places: WarningPlace[] } | null>(null)
  const openWarning = (attribute: string) => {
    const places = warningPlaces(readiness, connection.platformCode, attribute)
    return places.length ? { onRun: () => setWarningFix({ attribute, places }) } : null
  }
  const openGroup = fixGroups(readiness).find(group => group.categoryScope === fixScope)
  const state = settling ? 'settling' : nothing && blocked.length ? 'error' : bulkPublishCardState(summary)
  const format = (value: number) => value.toLocaleString('tr-TR')
  const readinessDetail = blocked.length + unread.length ? [
    `${format(readiness?.readyCount ?? 0)} hazır`, ...(blocked.length ? [`${format(blocked.length)} eksik`] : []), ...(unread.length ? [`${format(unread.length)} okunamadı`] : []),
    ...(there ? [`${format(there)} zaten yayında`] : []), ...(cutCount ? [`${format(cutCount)} bağlantısı koparıldı`] : [])
  ].join(', ') : null
  const detail = readinessDetail ?? summary?.detail
  const gapLabel = `${format(blocked.length)}/${format(checkedCount)} Üründe Zorunlu Eksik`
  const settledStatus = blocked.length
    ? <button type="button" className="publish-gap-pill" aria-label={`${gapLabel}. ${storeName} eksiklerini gider`} disabled={locked} onClick={onShowGaps}>
      <i aria-hidden="true" /><span>{gapLabel}</span><UiIcon name="chevronRight" size={12} />
    </button>
    : unread.length ? <span className="publish-platform-status status-neutral"><i aria-hidden="true" />Durum Okunamadı</span>
    : summary ? <BulkPublishStatusPill summary={summary} modelTip={modelTip} platformName={storeName} tipId={`${statusId}-models`} /> : '—'
  // A warning is fixed over this window: the store category's fields on that field (BulkWarningFix), else its value mappings.
  // One count, as in the single window; the line under the store's name says how many variants stay back.
  const warningCount = leftOutVariants + warnings.length
  const warningBadge = warningCount > 0 && !allLive && <PublishIssueBadge id={`${statusId}-warnings`} label={`${format(warningCount)} uyarı`} heading="" rows={[]} leftOut={leftOut}
    optionalHeading={warnings.length === 1 ? 'İsteğe bağlı özellik uyarısı' : `${warnings.length} isteğe bağlı özellik uyarısı`}
    optionalRows={warnings.map(({ fixable, scope, ...row }) => ({ ...row, ...(openWarning(row.title) ?? (fixable && scope ? { onRun: () => setFixScope(scope) } : { href: mappingsPage })) }))} />
  return <article className={`publish-platform-card is-state-${state}${selected && !settling ? ' selected' : ''}${settling ? ' is-settling' : ''}`} aria-busy={settling || undefined}>
    <button type="button" className="publish-platform-card-head" onClick={onToggle} aria-pressed={selected} aria-describedby={statusId} disabled={locked || settling || allLive || nothing}
      title={allLive ? 'Seçili kayıtlar bu platformda zaten yayında.' : nothing && unread.length ? 'Seçili ürünlerden yayına hazır olduğu bilinen yok.'
        : nothing && blocked.length && !there && !cutCount ? 'Seçili ürünlerin hepsinde zorunlu eksik var.'
        : nothing ? `Gönderilecek kayıt yok.${cutCount ? ' Koparılan ürün için: Platform menüsünden Bağlantıyı Geri Al.' : ''}` : undefined}>
      <span className={`publish-platform-mark ${connection.platformCode.trim().toLocaleLowerCase('tr-TR')}`}>{logo
        ? <img className={`publish-platform-logo ${platformLogoClass(connection.platformCode)}`} src={logo} alt="" aria-hidden="true" />
        : <b aria-hidden="true">{storeName.trim().charAt(0).toLocaleUpperCase('tr-TR') || 'R'}</b>}</span>
      <span><strong>{storeName}</strong><small>{cardSubtitle({ settling, allLive, nothing, allCut, blocked: blocked.length, unread: unread.length, leftOut: leftOutVariants, selected })}</small></span>
      <i className={`publish-platform-toggle${selected && !settling ? ' on' : ''}`} aria-hidden="true"><b /></i>
    </button>
    <dl className="publish-platform-facts">
      <div><dt>Mağaza</dt><dd title={connection.externalStoreId ? `Mağaza no: ${connection.externalStoreId}` : undefined}>{connection.displayName || connection.externalStoreId || '—'}</dd></div>
      <div><dt>Platform</dt><dd>{platformName}</dd></div>
      <div><dt>Bağlantı</dt><dd><span className="publish-platform-status active"><i aria-hidden="true" />Aktif Bağlantı</span></dd></div>
      <div className="publish-platform-fact-publication"><dt>Yayın Durumu</dt><dd id={statusId}>{settling
        ? <span className="publish-platform-status status-neutral"><i aria-hidden="true" />Kontrol ediliyor</span>
        : <>{settledStatus}{warningBadge}</>}</dd>{!settling && detail && <small
        className={unread.length > 0 ? `publish-unread-line${blocked.length ? '' : ' is-only'}` : undefined}>{detail}{unread.length > 0 && <button
        type="button" className="publish-unread-retry" aria-label={`${storeName}: okunamayan ${format(unread.length)} kaydı yeniden dene`} disabled={locked}
        onClick={() => onRetryUnread(unread.map(entry => entry.productId))}>Yeniden Dene</button>}</small>}</div>
    </dl>
    {warningFix && <BulkWarningFix connection={connection} storeName={storeName} attribute={warningFix.attribute} places={warningFix.places} onChecked={onMappingsSaved} onClose={() => setWarningFix(null)}
      left={readiness && new Set(warningPlaces(readiness, connection.platformCode, warningFix.attribute).map(place => place.categoryId))} />}
    {openGroup && <MissingValueMappingDialog connectionId={connection.id} platformName={storeName} categoryScope={openGroup.categoryScope} fixes={openGroup.fixes} onClose={() => setFixScope(null)} onSaved={() => onMappingsSaved()} />}
  </article>
}

// The "Yayın Durumu" pill: on hover or keyboard focus a tooltip lists each selected model code's live records on this
// store, the incomplete ones first. It is drawn on the page body, fixed to the screen, so the card and the popup's
// scrolling body never clip it.
function BulkPublishStatusPill({ summary, modelTip, platformName, tipId }: { summary: BulkPublishStatusSummary; modelTip: BulkPublishModelTooltip | null; platformName: string; tipId: string }) {
  const pillRef = useRef<HTMLSpanElement>(null)
  const [place, setPlace] = useState<{ top: number; left: number; above: boolean } | null>(null)
  const hasTip = Boolean(modelTip?.rows.length)
  const show = () => {
    if (!pillRef.current || !hasTip) return
    // The room below ends at the popup's Yayınla bar, not at the window's edge.
    const { bottom, anchor: rect } = publishPopoverBounds(pillRef.current)
    const spaceBelow = bottom - rect.bottom
    const above = spaceBelow < 300 && rect.top > spaceBelow
    setPlace({ top: above ? rect.top - 8 : rect.bottom + 8, left: Math.min(window.innerWidth - 16, Math.max(rect.right, 16 + 320)), above })
  }
  const hide = () => setPlace(null)
  return <>
    {/* eslint-disable-next-line jsx-a11y/no-noninteractive-tabindex, jsx-a11y/no-static-element-interactions -- tooltip trigger: focusable so keyboards can read the per model list, Escape hides it */}
    <span ref={pillRef} className={`publish-platform-status status-${summary.tone}${hasTip ? ' has-model-tip' : ''}`} tabIndex={hasTip ? 0 : undefined} aria-describedby={place ? tipId : undefined}
      onMouseEnter={show} onMouseLeave={hide} onFocus={show} onBlur={hide} onKeyDown={event => { if (event.key === 'Escape' && place) { event.stopPropagation(); hide() } }}><i aria-hidden="true" />{summary.label}</span>
    {place && modelTip && createPortal(<div id={tipId} role="tooltip" className={`bulk-publish-model-tip${place.above ? ' is-above' : ''}`} style={{ top: place.top, left: place.left }}>
      <strong>{platformName}, Model Kodlarına Göre</strong>
      <ul>{modelTip.rows.map(row => <li key={row.modelCode} className={row.complete ? 'is-complete' : row.missing ? 'is-missing' : 'is-unknown'}><b>{row.modelCode}</b><span>{row.text}</span></li>)}</ul>
      {modelTip.moreCount > 0 && <small>ve {modelTip.moreCount.toLocaleString('tr-TR')} model daha</small>}
    </div>, document.body)}
  </>
}
