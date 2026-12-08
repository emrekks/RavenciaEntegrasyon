// Entegrasyonlar (/integrations, /integrations/:id).
import type { ApiAnswer } from '../../../shared/api/api-answer'
import { Fragment, Suspense, lazy, useEffect, useEffectEvent, useId, useLayoutEffect, useRef, useState, type FormEvent, type MouseEvent, type ReactNode } from 'react'
import { platformDisplayName, platformDisplayNames, platformDisplayOrder, knownPlatformName, connectionTitle, TRENDYOL_EFATURAM_CODE } from '../../../shared/platform-names'
import { Link, Navigate, useParams, useSearchParams } from 'react-router'
import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query'
import { hubApi, hubPoll } from '../../../shared/api'
import { automaticWritesBaselineMessage, cadenceChoices, connectionActiveFeedback, disconnectDialogDescription, cadenceNote, cadenceShortText, idleRuleText, type SyncCadence, connectionEnvironmentLabel, connectionStatusLabel, connectionTestFeedback, credentialRequestBody, credentialSaveFailureTitle, credentialSaveFeedback, credentialSavedUnverifiedCode, integrationPlatformFilters, invoiceCreationFeedback, priceStockMonitorQueryKey, readIntegrationListState, stageTestOrderAvailable, trendyolUserAgentNotice, writeIntegrationListState, type IntegrationListState } from './integration-helpers'
import { Busy, ErrorBox, Tabs, TitleHint, UiIcon, useConfirmDialog, DialogSurface, FieldLabel, useBackTarget, useDockHost } from '../../../shared/components'
import { newIdempotencyKey } from '../../../shared/idempotency'
import { ReauthInputs, reauthBody, reauthReady, useSecondFactorEnabled } from '../../../shared/reauth'
import { useJobOutcomeNotice } from '../../../shared/job-outcome-notice'
import { NoticeToast } from '../../../shared/components/NoticeToast'
import { statusLabel } from '../../../shared/status-labels'
import { platformLogoClass, platformLogoSource } from '../../../shared/platform-logos'
import { PlatformSquareMark } from '../../../shared/platform-square-mark'
import { webhookSetupText, type WebhookSetup } from '../webhook-setup'
import { instantNotificationsQueryKey, instantNotificationStateLabel, routeOnlyWebhookMessage, type InstantNotificationStatus } from '../instant-notification-status'
import { RrModal, titleTr } from '../../../shared/ui/rr-components'
import { externalWriteEvidenceState, externalWriteGroupState } from '../external-write-group-state'
import { PanelPriceOffersLine } from './PanelPriceOffersLine'
import { WritePermissionCard } from './WritePermissionCard'
import { panelPriceOfferNotice, panelPriceOffersPath, panelPriceOffersQueryKey, type PanelPriceOfferPreview } from './panel-price-offers'
import { saveExternalWriteGroup as saveExternalWriteGroupRequest } from '../external-write-group-save'
import { lockPageScroll } from '../../../shared/hooks/useScrollLock'
import { appendNotification, failureNotice, inferNotificationTarget, isExternalWriteMessage, notificationError, notificationLinks, notificationPlatformName } from '../../../shared/notifications'
import { isOrderMarketplacePlatform, supportsSyncPolicy, supportsSyncPolicyManagement, syncIntervalText, syncPolicyIntervalChoices } from '../marketplace-platform-support'
import { flowsNeedingAttention, syncPolicyFlowState } from '../sync-policy-health'
import { SyncPolicyStalledAlert } from '../sync-policy-stalled-alert'
import { connectionFullResetSupported, type ConnectionFullResetJob } from '../connection-data-reset'
import { ConnectionFullResetPanel, fullResetFinishedFeedback } from './ConnectionFullResetPanel'
import { useFullStockFlow } from './full-stock-flow'
const FullStockFlowRow = lazy(() => import('./FullStockFlowRow').then(module => ({ default: module.FullStockFlowRow })))
import { fullStockFlowGlyph, fullStockTitleFor } from './full-stock-reconcile'
const FullStockReconcilePanel = lazy(() => import('./FullStockReconcilePanel').then(module => ({ default: module.FullStockReconcilePanel })))
import { shopifyStoreDisplayName } from '../shopify-store-name'
import { shouldLoadConnectionCapabilities } from '../connection-capability-query'
import { viewTabLabel } from '../../../shared/view-tabs'
import { formatDateTime, formatIstanbul } from '../../../shared/format-date'
import { Badge, Connection, DateText, Empty, IntegrationFeedback, MappingStateGlyph } from '../shared'
import { activationErrorMessage, ConnectionAuthAlert, ConnectionAuthBadge, connectionAuthSummary } from './connection-auth-alert'
import { PttAvmRestProbeButton } from './pttavm-rest-probe'
import { useDismissable } from '../../../shared/hooks/useDismissable'
import { viewportBottomEdge } from '../../../shared/viewport-clamp'
// Styles of this route only (their rules are scoped to its own containers).
import '../n11-price-stock-send.css'
import '../integrations-sade.css'
import '../integration-settings-sade.css'
import { PanelSelect } from '../../../shared/PanelSelect'
import { EmptyState } from '../../../shared/components/EmptyState'
import { connectionQueries, queryKeys } from '../../../shared/api/query-keys'

type SyncPolicy = Omit<ApiAnswer<'getConnectionsByIdSyncPolicies'>[number], 'cadence'> & { cadence: SyncCadence | null }
// A connection's notices name the connection: its marketplace and store come from the connection already loaded.
function IntegrationFeedbackToast({ feedback, connectionId, onClose }: { feedback: IntegrationFeedback | null; connectionId?: string; onClose: () => void }) {
  useEffect(() => {
    if (!feedback) return
    const scopedConnectionId = feedback.context?.connectionId ?? connectionId
    // A notice about the connection itself opens that connection, not the list of every integration.
    const inferred = inferNotificationTarget(feedback.message)
    const connectionTarget = scopedConnectionId && (!inferred || inferred.href === '/integrations') ? { href: notificationLinks.connection(scopedConnectionId, isExternalWriteMessage(feedback.message) ? 'yaz' : undefined), label: 'Entegrasyona Git' } : undefined
    const target = feedback.target !== undefined ? feedback.target : feedback.context?.target !== undefined ? feedback.context.target : connectionTarget
    appendNotification({ ...feedback.context, connectionId: scopedConnectionId, title: feedback.title ?? feedback.context?.title, message: feedback.message, kind: feedback.kind, target, details: feedback.details ?? feedback.context?.details })
  }, [feedback, connectionId])
  if (!feedback) return null
  return <NoticeToast key={`${feedback.kind}:${feedback.message}`} kind={feedback.kind} title={feedback.title} message={feedback.message} onClose={onClose} durationMs={5000} />
}
const activePlatformCodes = new Set(['TRENDYOL', 'TRENDYOL_EFATURAM', 'SHOPIFY', 'HEPSIBURADA', 'N11', 'PAZARAMA', 'PTTAVM'])
// Ravencia's integrator user on the Hepsiburada Partner panel: the form starts with it and keeps it after a save or reload.
const hepsiburadaDefaultIntegratorUsername = 'ravencia_dev'
function credentialLabel(item: Connection) { return item.platformCode === 'TRENDYOL_EFATURAM' && item.lastErrorCode === 'EFATURAM_CONFIGURATION_UNAVAILABLE' ? 'Yenileme gerekli' : item.hasCredential ? 'Şifreli kayıtlı' : 'Bekleniyor' }
function hepsiburadaCredentialHelp(item: Connection) {
  if (item.lastErrorCode === 'HEPSIBURADA_AUTHENTICATION_UNVERIFIED') return 'Bu ortamda HTTP Basic Auth etkin değil; dış istek gönderilmedi.'
  if (item.lastErrorCode === 'HEPSIBURADA_CREDENTIALS_REJECTED' || item.lastErrorCode === 'HEPSIBURADA_AUTHENTICATION_FAILED') return 'Hepsiburada HTTP 401 verdi: entegratör kullanıcı adı ve servis anahtarı eşleşmiyor veya canlı ortam için değil. Aynı aktif Entegratörlerim kaydındaki kullanıcı adı ile canlı servis anahtarını birlikte yeniden şifreli kaydedin.'
  if (item.lastErrorCode === 'HEPSIBURADA_ACCESS_FORBIDDEN') return 'Hepsiburada erişimi reddetti (403). Mağaza ID’sini ve entegratörün bu mağaza için API yetkisini kontrol edin.'
  return item.hasCredential
    ? 'Hepsiburada HTTP Basic Auth için entegratör kullanıcı adı ile aynı kaydın servis anahtarını kullanır. Mağaza ID’si ayrı kapsam bilgisidir; gizli değerler şifreli saklanır.'
    : 'Hepsiburada servis anahtarı bekleniyor.'
}
function credentialHelp(item: Connection) { return item.platformCode === 'HEPSIBURADA' ? hepsiburadaCredentialHelp(item) : item.platformCode === 'PTTAVM' ? item.hasCredential ? 'API kullanıcı adı ve şifresi şifreli kaydedildi; değerler tekrar gösterilmez.' : 'PttAVM API kullanıcı adı ve şifresi bekleniyor. PttAVM satıcı panelinde Hesap Yönetimi → Entegrasyon Bilgileri ekranında yer alır.' : item.platformCode === 'PAZARAMA' ? item.hasCredential ? 'Client Id ve Client Secret şifreli kaydedildi; değerler tekrar gösterilmez.' : 'Pazarama API bilgileri bekleniyor. Pazarama satıcı panelinde Hesabım → Entegrasyon Bilgileri altından alınır.' : item.platformCode === 'N11' ? item.hasCredential ? 'App Key ve App Secret şifreli kaydedildi; değerler tekrar gösterilmez.' : 'N11 API anahtarı bekleniyor. N11 satıcı panelinde Hesabım → API Hesapları altından alınır.' : item.platformCode === 'TRENDYOL_EFATURAM' && item.lastErrorCode === 'EFATURAM_CONFIGURATION_UNAVAILABLE' ? 'E-Faturam hesap e-postası ve parolasıyla şifreli kaydı yenileyin.' : item.platformCode === 'SHOPIFY' ? item.hasCredential ? 'Uygulama tokenı şifreli kaydedildi; değer tekrar gösterilmez. Son 60 günden eski siparişler için read_all_orders izni gerekir.' : 'Shopify uygulama tokenı bekleniyor.' : item.hasCredential ? 'Şifreli kaydedildi; değerler tekrar gösterilmez.' : 'API bilgileri bekleniyor.' }
function connectionTestHelp(item: Connection) {
  if (item.platformCode === 'HEPSIBURADA' && (item.lastErrorCode === 'HEPSIBURADA_CREDENTIALS_REJECTED' || item.lastErrorCode === 'HEPSIBURADA_AUTHENTICATION_FAILED')) return 'Hepsiburada HTTP 401 verdi. Satıcı Paneli’nde Bilgilerim → Entegrasyon → Entegratör Bilgileri bölümündeki aynı aktif kaydın kullanıcı adı ve canlı servis anahtarını kullanın; servis anahtarını yenilediyseniz burada tekrar şifreli kaydedin.'
  if (item.platformCode === 'HEPSIBURADA' && item.lastErrorCode === 'HEPSIBURADA_ACCESS_FORBIDDEN') return 'Hepsiburada HTTP 403 verdi. Mağaza ID’sini ve entegratörün bu mağazaya/API uçlarına erişim yetkisini kontrol edin.'
  if (item.platformCode === 'HEPSIBURADA' && item.lastErrorCode === 'HEPSIBURADA_AUTHENTICATION_UNVERIFIED') return 'Kimlik doğrulama yapılandırması etkin olmadığı için istek gönderilmedi.'
  if (item.platformCode === 'HEPSIBURADA') return item.lastErrorCode ?? 'Bağlantı testi en fazla bir sipariş kaydı okur; pazaryerine yazma yapmaz.'
  if (item.platformCode === 'N11' && item.lastErrorCode === 'N11_CREDENTIALS_REJECTED') return 'N11 anahtarı reddetti. Satıcı panelinde Hesabım → API Hesapları ekranındaki güncel App Key ve App Secret’ı kaydedip yeniden test edin.'
  if (item.platformCode === 'N11' && item.lastErrorCode === 'N11_CREDENTIAL_FORMAT_INVALID') return 'Kayıtlı App Key veya App Secret içinde geçersiz karakter var. Değerleri N11 satıcı panelinden yeniden kopyalayıp kaydedin.'
  if (item.platformCode === 'N11' && item.lastErrorCode === 'N11_REST_ACCESS_DENIED') return 'Anahtarlar doğru ama bu API hesabında N11’in yeni (REST) servisleri kapalı. sellerintegration@n11.com adresine yazıp REST API erişiminin açılmasını isteyin.'
  if (item.platformCode === 'N11' && item.lastErrorCode === 'N11_STORE_MISMATCH') return 'Bu API anahtarı başka bir N11 mağazasına ait. Mağaza adını N11’deki gibi yazın ya da doğru mağazanın anahtarını girin.'
  if (item.platformCode === 'N11') return item.lastErrorCode ?? 'Bağlantı testi ürün ve sipariş listesinden en fazla birer kayıt okur; N11’e yazma yapmaz.'
  if (item.platformCode === 'PAZARAMA' && item.lastErrorCode === 'PAZARAMA_CREDENTIALS_REJECTED') return 'Pazarama Client Id ve Client Secret çiftini kabul etmedi. Satıcı panelinde Hesabım → Entegrasyon Bilgileri’ndeki güncel değerleri kaydedip yeniden test edin; orada yeni anahtar üretildiyse eskisi geçersiz olur.'
  if (item.platformCode === 'PAZARAMA' && item.lastErrorCode === 'PAZARAMA_CREDENTIAL_FORMAT_INVALID') return 'Kayıtlı Client Id veya Client Secret değerinde geçersiz karakter var. Değerleri Pazarama satıcı panelinden yeniden kopyalayıp kaydedin.'
  if (item.platformCode === 'PAZARAMA' && item.lastErrorCode === 'PAZARAMA_SCOPE_DENIED') return 'Pazarama bu API hesabına entegrasyon yetkisi vermiyor. Pazarama destekle API erişimini açtırın.'
  if (item.platformCode === 'PAZARAMA' && item.lastErrorCode === 'PAZARAMA_GATEWAY_BLOCKED') return 'Pazarama’nın güvenlik geçidi istekleri engelliyor (API yerine HTML sayfa dönüyor); kimlik bilgileri geçerli. Okumalar 15 dakikada bir yeniden denenir. Sürerse Pazarama destekten sunucu adresinin izinli listeye alınmasını isteyin.'
  if (item.platformCode === 'PAZARAMA' && item.lastErrorCode === 'PAZARAMA_ACCESS_DENIED') return 'Pazarama bu hesabın API erişimini reddetti (403); Client Id ve Client Secret geçerli, token veriliyor. Erişimi Pazarama destek açar. Okumalar 15 dakikada bir yeniden denenir.'
  if (item.platformCode === 'PAZARAMA') return item.lastErrorCode ?? 'Bağlantı testi ürün, sipariş ve marka listesinden en fazla birer kayıt okur; Pazarama’ya yazma yapmaz.'
  if (item.platformCode === 'PTTAVM' && item.lastErrorCode === 'PTTAVM_CREDENTIALS_REJECTED') return 'PttAVM API kullanıcı adı ve şifresini kabul etmedi. Satıcı panelinde Hesap Yönetimi → Entegrasyon Bilgileri ekranındaki API Kullanıcı Adı ve API Şifresi’ni olduğu gibi kopyalayıp kaydedin, ardından yeniden test edin; şifre değiştirildiyse eskisi geçersiz olur.'
  if (item.platformCode === 'PTTAVM' && item.lastErrorCode === 'PTTAVM_STORE_MISMATCH') return 'Bu API kullanıcısı başka bir PttAVM mağazasına ait. Entegrasyon Bilgileri ekranındaki Mağaza ID’yi girin ya da o mağazanın API kullanıcısını kullanın.'
  if (item.platformCode === 'PTTAVM' && item.lastErrorCode === 'PTTAVM_STORE_ID_INVALID') return 'Mağaza ID yalnız rakamlardan oluşmalıdır. Değeri Entegrasyon Bilgileri ekranından kopyalayın.'
  if (item.platformCode === 'PTTAVM' && item.lastErrorCode === 'PTTAVM_GATEWAY_BLOCKED') return 'PttAVM’nin güvenlik geçidi istekleri engelliyor (servis yerine HTML sayfa dönüyor). Geçici olabilir; okumalar 15 dakika sonra yeniden denenir.'
  if (item.platformCode === 'PTTAVM' && item.lastErrorCode === 'PTTAVM_REQUIRED_READ_CAPABILITY') return 'Kimlik bilgileri kabul edildi ama ürün veya sipariş okuması doğrulanamadı; bağlantı etkinleştirilemez. Ayrıntı yetenek listesinde.'
  if (item.platformCode === 'PTTAVM') return item.lastErrorCode ?? 'Bağlantı testi mağaza bilgisini, ana kategori listesini, son iki günün siparişlerini ve stok listesinin ilk sayfasını okur; PttAVM’ye yazma yapmaz.'
  if (item.platformCode === 'TRENDYOL_EFATURAM' && item.lastErrorCode === 'EFATURAM_ACCESS_TOKEN_REJECTED') return 'Giriş başarılı; sağlayıcı sign-in yanıtındaki taze JWT tokenını korumalı fatura API’sinde geçersiz veya süresi dolmuş olarak reddetti.'
  if (item.platformCode === 'SHOPIFY' && item.lastErrorCode === 'SHOPIFY_REQUIRED_READ_SCOPE') return 'Shopify uygulama tokenında read_products, read_inventory, read_orders ve read_locations okuma izinleri açık olmalı. Fiyat/stok dış yazması için write_products ve write_inventory gerekir. Son 60 günden eski siparişler için ayrıca read_all_orders erişimi gerekir. İzinleri açtıktan sonra yeni token oluşturup burada şifreli kaydedin.'
  if (item.platformCode === 'SHOPIFY') return item.lastErrorCode ? `Shopify doğrulaması başarısız: ${item.lastErrorCode}` : 'Mağaza, izinler, para birimi ve depolar son testte kontrol edilir.'
  return item.lastErrorCode ?? 'Hata kaydı yok'
}
// `busy`: the action is on its way; the window stays open until it answers (RrModal locked).
function ReferenceActionDialog({ id, title, description, confirmLabel, confirmDisabled, busy = false, destructive = false, onClose, onConfirm, children }: { id: string; title: string; description: string; confirmLabel: string; confirmDisabled?: boolean; busy?: boolean; destructive?: boolean; onClose: () => void; onConfirm: () => void; children?: ReactNode }) {
  return <RrModal role="alertdialog" describedBy={`${id}-description`} crumb="Bağlantı İşlemi" title={title} size="md" locked={busy} onClose={onClose}
    foot={<><span className="rr-note" /><button type="button" className="rr-btn" onClick={onClose}>Vazgeç</button><button type="button" className={destructive ? 'rr-btn rr-solid' : 'rr-btn rr-primary'} onClick={() => onConfirm()} disabled={confirmDisabled}>{confirmLabel}</button></>}>
    <p id={`${id}-description`} className="rr-lead">{description}</p>{children}
  </RrModal>
}
// Verileri Sıfırla: the connection's Tam Sıfırlama (every record of it goes, its settings stay).
function ConnectionDataResetDialog({ item, onClose, onFeedback, onFullResetFinished }: { item: Connection; onClose: () => void; onFeedback: (feedback: IntegrationFeedback) => void; onFullResetFinished: (job: ConnectionFullResetJob) => void }) {
  return <div className="workspace-modal-backdrop reference-action-backdrop" role="presentation" onMouseDown={onClose}>
    <DialogSurface as="section" onClose={onClose} className="workspace-modal data-reset-dialog" role="alertdialog" aria-labelledby={`reset-data-${item.id}-title`} onMouseDown={event => event.stopPropagation()}>
      <header><div className="data-reset-title"><PlatformSquareMark code={item.platformCode} name={item.displayName} /><div><h2 id={`reset-data-${item.id}-title`}>Verileri Sıfırla</h2><p>{item.displayName} · {connectionEnvironmentLabel(item.platformCode, item.environment)}</p></div></div><button type="button" className="modal-close" onClick={onClose} aria-label="Pencereyi kapat"><UiIcon name="close" /></button></header>
      <ConnectionFullResetPanel item={item} onFeedback={onFeedback} onFinished={onFullResetFinished} onCancel={onClose} />
    </DialogSurface>
  </div>
}
function ReferenceConnectionCard({ item, onSaved, onFeedback: emitFeedback }: { item: Connection; onSaved: () => void; onFeedback: (feedback: IntegrationFeedback) => void }) {
  // Every notice of the card names its connection (marketplace and store).
  const onFeedback = (feedback: IntegrationFeedback) => emitFeedback({ ...feedback, context: { platformCode: item.platformCode, connectionId: item.id, storeName: item.displayName, ...feedback.context } })
  const client = useQueryClient()
  const efaturam = item.platformCode === 'TRENDYOL_EFATURAM'
  const shopify = item.platformCode === 'SHOPIFY'
  // An id label only sits over an id: E-Faturam, N11 and Pazarama store a name the owner typed, so they say so.
  const storeFactLabel = efaturam ? 'Bağlantı Adı' : shopify ? 'Shopify Mağazası' : item.platformCode === 'HEPSIBURADA' ? 'Hepsiburada Mağaza ID' : item.platformCode === 'N11' || item.platformCode === 'PAZARAMA' ? 'Mağaza Adı' : item.platformCode === 'PTTAVM' ? 'Mağaza ID' : 'Mağaza Kimliği (Seller ID)'
  const [menuOpen, setMenuOpen] = useState(false)
  const [disconnectOpen, setDisconnectOpen] = useState(false)
  const [deleteOpen, setDeleteOpen] = useState(false)
  const [resetOpen, setResetOpen] = useState(false)
  const [settingsOpen, setSettingsOpen] = useState(false)
  // The settings window opens on this card and can switch to any other connection from its title.
  const [settingsConnectionId, setSettingsConnectionId] = useState(item.id)
  const referenceMenuRef = useRef<HTMLDivElement>(null)
  const referenceMenuPopoverRef = useRef<HTMLDivElement>(null)
  const [menuPlacement, setMenuPlacement] = useState<'down' | 'up'>('down')
  const [menuMaxHeight, setMenuMaxHeight] = useState<number | null>(null)
  const [deleteConfirmation, setDeleteConfirmation] = useState('')
  // Bağlantıyı Sil takes the password again (and the authenticator code when it is on).
  const mfa = useSecondFactorEnabled()
  const [deletePassword, setDeletePassword] = useState('')
  const [deleteFactor, setDeleteFactor] = useState('')
  const connected = item.status === 'ACTIVE' || item.status === 'VERIFIED'
  const hidden = item.status === 'HIDDEN'
  // The platforms the server plans a first import for (MarketplaceConnectionService.CreateInitialDataSyncPlan).
  const supportsInitialDataSync = ['TRENDYOL', 'SHOPIFY', 'HEPSIBURADA', 'N11', 'PAZARAMA', 'PTTAVM'].includes(item.platformCode)
  useEffect(() => {
    if (!settingsOpen) return
    const closeOnEscape = (event: globalThis.KeyboardEvent) => { if (event.key === 'Escape') setSettingsOpen(false) }
    const unlockScroll = lockPageScroll()
    document.addEventListener('keydown', closeOnEscape)
    return () => { unlockScroll(); document.removeEventListener('keydown', closeOnEscape) }
  }, [settingsOpen])
  useDismissable(menuOpen, [referenceMenuRef], () => setMenuOpen(false))
  const test = useMutation({ mutationFn: () => hubApi<ApiAnswer<'postConnectionsByIdTestJobs'>>(`/connections/${item.id}/test-jobs`, { method: 'POST', headers: { 'Idempotency-Key': newIdempotencyKey() }, body: '{}' }), onSuccess: async result => { onFeedback(connectionTestFeedback(notificationPlatformName(item.platformCode) ?? item.platformCode, result)); await Promise.all([client.invalidateQueries({ queryKey: queryKeys.connection(item.id) }), client.invalidateQueries({ queryKey: queryKeys.capabilities(item.id) }), client.invalidateQueries({ queryKey: queryKeys.syncPolicies(item.id) }), client.invalidateQueries({ queryKey: queryKeys.writePermission(item.id) })]); onSaved() }, onError: reason => { const failure = notificationError(reason, 'Bağlantı testi başlatılamadı.'); onFeedback({ kind: 'error', title: 'Bağlantı Testi Başlatılamadı', message: failure.message, context: { operation: 'Bağlantı testi', code: failure.code } }) } })
  const initialDataSync = useMutation({ mutationFn: () => hubApi<ApiAnswer<'postConnectionsByIdInitialDataSyncJobs'>>(`/connections/${item.id}/initial-data-sync-jobs`, { method: 'POST', headers: { 'Idempotency-Key': newIdempotencyKey(), 'If-Match': `"v${item.version}"` }, body: '{}' }), onSuccess: async () => { onFeedback({ kind: 'info', title: 'Geçmiş Veri Çekimi Sıraya Alındı', message: `${item.displayName} için platformun izin verdiği en geniş tarih aralığı taranacak. Uzun sürebilir; sonucu İşlem Takibi’nde görebilirsiniz.` }); await Promise.all([client.invalidateQueries({ queryKey: queryKeys.jobs() }), client.invalidateQueries({ queryKey: queryKeys.orders() }), client.invalidateQueries({ queryKey: queryKeys.returns() }), client.invalidateQueries({ queryKey: queryKeys.products() }), client.invalidateQueries({ queryKey: queryKeys.dashboardBootstrap() })]) }, onError: reason => onFeedback(failureNotice(reason, 'İlk veri çekimi başlatılamadı.')) })
  const disconnect = useMutation({ mutationFn: () => hubApi<ApiAnswer<'putConnectionsByIdActive'>>(`/connections/${item.id}/active`, { method: 'PUT', headers: { 'Idempotency-Key': newIdempotencyKey(), 'If-Match': `"v${item.version}"` }, body: JSON.stringify({ active: false }) }), onSuccess: result => { setDisconnectOpen(false); onFeedback(connectionActiveFeedback(false, result?.webhookNotice, notificationPlatformName(item.platformCode))); void client.invalidateQueries({ queryKey: instantNotificationsQueryKey(item.id) }); void client.invalidateQueries({ queryKey: queryKeys.writePermission(item.id) }); onSaved() }, onError: reason => onFeedback(failureNotice(reason, 'Bağlantı pasife alınamadı.')) })
  const activate = useMutation({ mutationFn: () => hubApi<ApiAnswer<'putConnectionsByIdActive'>>(`/connections/${item.id}/active`, { method: 'PUT', headers: { 'Idempotency-Key': newIdempotencyKey(), 'If-Match': `"v${item.version}"` }, body: JSON.stringify({ active: true }) }), onSuccess: result => { onFeedback(connectionActiveFeedback(true, result?.webhookNotice, notificationPlatformName(item.platformCode))); void client.invalidateQueries({ queryKey: instantNotificationsQueryKey(item.id) }); void client.invalidateQueries({ queryKey: queryKeys.writePermission(item.id) }); onSaved() }, onError: reason => onFeedback({ kind: 'error', message: activationErrorMessage(reason) }) })
  // Removed records show on every screen (orders, invoices, reports, dashboard, jobs), so all of them read again, as
  // the database cleanup in Ayarlar does.
  const afterDataRemoved = () => { void client.invalidateQueries(); onSaved() }
  const deepDelete = useMutation({ mutationFn: () => hubApi<ApiAnswer<'postConnectionsByIdDeepDelete'>>(`/connections/${item.id}/deep-delete`, { method: 'POST', headers: { 'Idempotency-Key': newIdempotencyKey(), 'If-Match': `"v${item.version}"` }, body: JSON.stringify({ confirmation: deleteConfirmation, ...reauthBody(deletePassword, deleteFactor) }) }), onSuccess: result => { setDeleteOpen(false); setDeleteConfirmation(''); setDeletePassword(''); setDeleteFactor(''); onFeedback(result?.webhookNotice ? { kind: 'info', title: 'Bağlantı Silindi', message: `Bağlantı ve bağlı veriler silindi. ${result.webhookNotice}` } : { kind: 'success', title: 'Bağlantı Silindi', message: 'Bağlantı ve bağlı veriler silindi.' }); afterDataRemoved() }, onError: reason => onFeedback(failureNotice(reason, 'Bağlantı ve bağlı veriler silinemedi.')) })
  // A Production connection that passed its test after a change of settings is VERIFIED: it reads, but the marketplace
  // takes nothing from it (invoices, stock, prices) until it is activated, so the menu offers that as well.
  const awaitingActivation = item.status === 'VERIFIED' && item.environment !== 'STAGE'
  const menuActions = [
    ...(awaitingActivation ? [{ key: 'activate', label: 'Bağlantıyı Aktifleştir', disabled: disconnect.isPending || activate.isPending, run: () => { setMenuOpen(false); activate.mutate() } }] : []),
    { key: 'settings', label: 'Bağlantı Ayarlarını Aç', disabled: false, run: () => { setMenuOpen(false); setSettingsConnectionId(item.id); setSettingsOpen(true) } },
    { key: 'connection', label: connected ? 'Bağlantıyı Pasife Al' : 'Bağlantıyı Aktifleştir', disabled: disconnect.isPending || activate.isPending, run: () => { setMenuOpen(false); if (connected) setDisconnectOpen(true); else activate.mutate() } },
    { key: 'test', label: 'Bağlantıyı Test Et', displayLabel: test.isPending ? 'Test Ediliyor…' : 'Bağlantıyı Test Et', disabled: test.isPending, run: () => { setMenuOpen(false); test.mutate() } },
    { key: 'delete', label: 'Bağlantıyı Sil', disabled: false, run: () => { setMenuOpen(false); setDeleteOpen(true) } },
    ...(supportsInitialDataSync ? [{ key: 'initial-sync', label: 'Verileri Çek', displayLabel: initialDataSync.isPending ? 'Kuyruğa Alınıyor…' : 'Verileri Çek', disabled: !connected || !item.hasCredential || initialDataSync.isPending, run: () => { setMenuOpen(false); initialDataSync.mutate() } }] : []),
    // An e-invoice connection has no Tam Sıfırlama (its records are its invoices); Bağlantıyı Sil covers it.
    ...(connectionFullResetSupported(item.platformCode) ? [{ key: 'reset', label: 'Verileri Sıfırla', disabled: false, run: () => { setMenuOpen(false); setResetOpen(true) } }] : []),
  ].sort((left, right) => left.label.localeCompare(right.label, 'tr-TR'))
  function updateMenuPlacement(trigger: HTMLButtonElement) {
    const triggerRect = trigger.getBoundingClientRect()
    const estimatedHeight = Math.min(420, menuActions.length * 40 + 12)
    const gap = 8
    const viewportPadding = 12
    // The room under it ends at the phone's bottom dock, not at the window's edge.
    const below = Math.max(0, viewportBottomEdge() - triggerRect.bottom - gap - viewportPadding)
    const above = Math.max(0, triggerRect.top - gap - viewportPadding)
    const next = below >= estimatedHeight ? 'down' : above >= estimatedHeight ? 'up' : below >= above ? 'down' : 'up'
    const available = next === 'up' ? above : below
    setMenuPlacement(next)
    setMenuMaxHeight(Math.min(420, available))
  }
  const placeMenu = useEffectEvent((trigger: HTMLButtonElement) => updateMenuPlacement(trigger))
  useLayoutEffect(() => {
    if (!menuOpen) {
      setMenuMaxHeight(null)
      return
    }
    const updatePlacement = () => {
      const trigger = referenceMenuRef.current?.querySelector<HTMLButtonElement>('.reference-menu-trigger')
      if (trigger) placeMenu(trigger)
    }
    updatePlacement()
    window.addEventListener('resize', updatePlacement)
    window.addEventListener('scroll', updatePlacement, true)
    return () => {
      window.removeEventListener('resize', updatePlacement)
      window.removeEventListener('scroll', updatePlacement, true)
    }
  }, [menuOpen])
  function toggleReferenceMenu(event: MouseEvent<HTMLButtonElement>) {
    if (menuOpen) {
      setMenuOpen(false)
      return
    }
    updateMenuPlacement(event.currentTarget)
    setMenuOpen(true)
  }
  const privateDataHidden = hidden || !connected
  // The card also warns when a flow is late past its window or partly failing (the same reading as Akış Sağlığı).
  const flowPolicies = useQuery({ queryKey: queryKeys.syncPolicies(item.id), queryFn: ({ signal }) => hubPoll<SyncPolicy[]>(`/connections/${item.id}/sync-policies`, { signal }), enabled: connected && !hidden && supportsSyncPolicyManagement(item.platformCode), staleTime: 60_000, refetchInterval: 300_000, refetchIntervalInBackground: false })
  // The stock and price control counts as on the connection's Genel Bakış (same query, shared cache).
  const fullStockCard = useFullStockFlow(item.id, connected && !hidden && isOrderMarketplacePlatform(item.platformCode))
  const flowAttention = { count: (fullStockCard?.flow.issue ? 1 : 0) + flowsNeedingAttention((flowPolicies.data ?? []).filter(policy => !['PRODUCTS', 'PRODUCT_WRITE', 'PRICE_STOCK_WRITE'].includes(policy.resourceType) && supportsSyncPolicy(item.platformCode, policy.resourceType))).length }
  const testSummary = connectionAuthSummary(item)
  const authSummary = connectionAuthSummary(item, flowAttention)
  return <article className={`integration-card reference-integration-card ${hidden ? 'reference-integration-card-hidden' : connected ? 'reference-integration-card-active' : 'reference-integration-card-error'}${menuOpen ? ' reference-integration-card-menu-open' : ''}`} onClickCapture={event => { const target = event.target; if (target instanceof Element && target.closest('.reference-menu-popover a')) { event.preventDefault(); setMenuOpen(false); setSettingsOpen(true) } }}>
    <div className="reference-integration-accent" aria-hidden="true" />
    <header className="reference-integration-header">
      <div className="reference-integration-brand"><img className={`reference-provider-logo ${platformLogoClass(item.platformCode)}`} src={platformLogoSource(item.platformCode) ?? '/platforms/trendyol.webp'} alt="" aria-hidden="true" /><div><h2>{connectionTitle(item.platformCode, item.displayName)}</h2>{authSummary && !hidden ? <ConnectionAuthBadge item={item} flows={flowAttention} /> : <span className={`reference-connection-state ${hidden ? 'hidden' : awaitingActivation ? 'pending' : connected ? 'connected' : 'inactive'}`}><MappingStateGlyph state={connected && !hidden && !awaitingActivation ? 'done' : 'none'} />{hidden ? 'Veriler Gizli' : awaitingActivation ? 'Bağlı, Aktifleştirilmedi' : connected ? 'Bağlı ve Aktif' : connectionStatusLabel(item.status) ?? 'Pasif'}</span>}</div></div>
      <div className="reference-integration-menu" ref={referenceMenuRef}><button type="button" className="reference-menu-trigger" aria-label="Entegrasyon seçenekleri" aria-expanded={menuOpen} onClick={toggleReferenceMenu}><UiIcon name="moreVertical" /></button>{menuOpen && <div ref={referenceMenuPopoverRef} className={`reference-menu-popover opens-${menuPlacement}`} style={menuMaxHeight === null ? undefined : { maxHeight: `${menuMaxHeight}px` }} role="menu">{menuActions.map(action => <button type="button" key={action.key} role="menuitem" className={action.key === 'delete' || action.key === 'reset' ? 'is-danger' : undefined} disabled={action.disabled} onClick={action.run}>{action.displayLabel ?? action.label}</button>)}</div>}</div>
    </header>
      {privateDataHidden ? <div className="reference-integration-body is-passive" role="status" aria-label={hidden ? 'Veriler gizli' : 'Bağlantı pasif; bilgiler gizli'}><div className="reference-data-point"><span>{storeFactLabel}</span><strong>Gizli</strong></div><div className="reference-data-point"><span>Kimlik Bilgileri</span><strong>Gizli</strong></div><div className="reference-data-point"><span>Ortam</span><strong>{connectionEnvironmentLabel(item.platformCode, item.environment)}</strong></div><div className="reference-data-point"><span>Dış Yazma</span><strong>Kapalı</strong></div></div> : <div className="reference-integration-body"><div className="reference-data-point"><span>{storeFactLabel}</span><strong title={shopify ? shopifyStoreDisplayName(item.externalStoreId) || undefined : item.externalStoreId || undefined}>{shopify ? shopifyStoreDisplayName(item.externalStoreId) || 'Tanımlanmadı' : item.externalStoreId || 'Tanımlanmadı'}</strong></div><div className="reference-data-point"><span>Kimlik Bilgileri</span><strong>{credentialLabel(item)}</strong></div><div className="reference-data-point"><span>Ortam</span><strong>{connectionEnvironmentLabel(item.platformCode, item.environment)}</strong></div><div className="reference-data-point"><span>Dış Yazma</span><strong>{item.externalWritesEnabled ? 'Açık' : 'Salt-okunur'}</strong></div></div>}
    <footer className="reference-integration-footer"><span>{shopify ? 'E-Ticaret' : efaturam ? 'E-Fatura' : 'Pazaryeri'}</span><div className="reference-footer-actions">{testSummary && item.hasCredential && <button type="button" className="reference-action reference-action-test" onClick={() => test.mutate()} disabled={test.isPending}>{test.isPending ? 'Test Ediliyor…' : 'Bağlantıyı Test Et'}</button>}<button type="button" className="reference-action" onClick={() => setSettingsOpen(true)} disabled={disconnect.isPending || activate.isPending || test.isPending}><UiIcon name="settings" /> Yönet</button></div></footer>
    {disconnectOpen && <ReferenceActionDialog id={`disconnect-${item.id}`} title="Bağlantıyı Pasife Al" description={disconnectDialogDescription(item.platformCode)} confirmLabel={disconnect.isPending ? 'Pasife Alınıyor…' : 'Onayla'} confirmDisabled={disconnect.isPending} busy={disconnect.isPending} onClose={() => setDisconnectOpen(false)} onConfirm={() => disconnect.mutate()} />}
     {deleteOpen && <ReferenceActionDialog id={`delete-${item.id}`} title="Bağlantıyı Sil" description="Bağlantı; sipariş, iade, fatura, ürün sorusu, eşleştirme ve ayarlarıyla kalıcı olarak silinir. Yalnız bu mağazada olan ürünler de silinir; başka pazaryerinde de olan ürün kalır. Finans ve hakediş hareketleri silinmez. Kesilmiş mali fatura varsa bağlantı silinmez. Pazaryerine kaydedilmiş webhook da kapatılır." confirmLabel={deepDelete.isPending ? 'Temizleniyor…' : 'Kalıcı Olarak Sil'} confirmDisabled={deleteConfirmation !== item.displayName || !reauthReady(deletePassword, deleteFactor, mfa) || deepDelete.isPending} busy={deepDelete.isPending} destructive onClose={() => { setDeleteOpen(false); setDeleteConfirmation(''); setDeletePassword(''); setDeleteFactor('') }} onConfirm={() => deepDelete.mutate()}><label className="reference-action-confirmation">Onay için <b>{item.displayName}</b> yazın<input className="rr-in" value={deleteConfirmation} onChange={event => setDeleteConfirmation(event.target.value)} /></label><ReauthInputs idPrefix={`delete-${item.id}`} password={deletePassword} onPassword={setDeletePassword} factor={deleteFactor} onFactor={setDeleteFactor} mfa={mfa} disabled={deepDelete.isPending} fieldClassName="reference-action-confirmation" inputClassName="rr-in" /></ReferenceActionDialog>}
    {resetOpen && <ConnectionDataResetDialog item={item} onClose={() => setResetOpen(false)} onFeedback={onFeedback} onFullResetFinished={job => { onFeedback(fullResetFinishedFeedback(item.displayName, job)); afterDataRemoved() }} />}
    {settingsOpen && <div className="integration-settings-modal-backdrop" role="presentation" onMouseDown={() => setSettingsOpen(false)}><DialogSurface as="section" onClose={() => setSettingsOpen(false)} className="integration-settings-modal" aria-label={`${item.displayName} bağlantı ayarları`} onMouseDown={event => event.stopPropagation()}><IntegrationDetailWorkspace key={settingsConnectionId} id={settingsConnectionId} inline onClose={() => setSettingsOpen(false)} onSwitch={setSettingsConnectionId} /></DialogSurface></div>}
  </article>
}
export function IntegrationsPage() {
  const client = useQueryClient()
  const [createOpen, setCreateOpen] = useState(false)
  const [createPlatform, setCreatePlatform] = useState('TRENDYOL')
  const [createEnvironment, setCreateEnvironment] = useState('PRODUCTION')
  const [trendyolSellerDraft, setTrendyolSellerDraft] = useState('')
  const [trendyolUserAgentDraft, setTrendyolUserAgentDraft] = useState('')
  const userAgentNotice = trendyolUserAgentNotice(trendyolUserAgentDraft, trendyolSellerDraft)
  const [feedback, setFeedback] = useState<IntegrationFeedback | null>(null)
  const [filterOpen, setFilterOpen] = useState(false)
  // The view, status and platform filters live in the address (W16): Back and a refresh keep them.
  const [searchParams, setSearchParams] = useSearchParams()
  const { view, filter, platform: platformFilter } = readIntegrationListState(searchParams)
  const updateList = (patch: Partial<IntegrationListState>) => setSearchParams(current => writeIntegrationListState(current, patch), { replace: true })
  const setView = (next: IntegrationListState['view']) => updateList({ view: next })
  const setFilter = (next: IntegrationListState['filter']) => updateList({ filter: next })
  const setPlatformFilter = (next: IntegrationListState['platform']) => updateList({ platform: next })
  // ?yeni=1 opens the new connection form: a connection's settings send a seller there for another store or environment.
  const newConnectionRequested = searchParams.get('yeni') === '1'
  // ?baglanti=<id>[&sekme=<tab>] opens that connection's window over the list (links from the bell, the dashboard, old
  // /integrations/<id> links); closing it drops the two and leaves the list.
  const openConnectionId = searchParams.get('baglanti')
  const closeOpenConnection = () => setSearchParams(current => { const next = new URLSearchParams(current); next.delete('baglanti'); next.delete('sekme'); next.delete('ac'); return next }, { replace: true })
  useEffect(() => {
    if (!newConnectionRequested) return
    setCreateOpen(true)
    setSearchParams(current => { const next = new URLSearchParams(current); next.delete('yeni'); return next }, { replace: true })
  }, [newConnectionRequested, setSearchParams])
  useEffect(() => {
    if (!feedback) return
    const timeout = window.setTimeout(() => setFeedback(null), 5000)
    return () => window.clearTimeout(timeout)
  }, [feedback])
  const filterWrapRef = useRef<HTMLDivElement>(null)
  useDismissable(filterOpen, [filterWrapRef], () => setFilterOpen(false))
  const query = useQuery(connectionQueries.list<Connection>())
  const activeConnections = query.data?.items.filter(item => activePlatformCodes.has(item.platformCode)) ?? []
  const visibleConnections = activeConnections.filter(item => (view === 'ALL' || item.status === 'ACTIVE' || item.status === 'VERIFIED') && (platformFilter === 'ALL' || item.platformCode === platformFilter) && (filter === 'ALL' || (filter === 'ACTIVE' ? item.status === 'ACTIVE' || item.status === 'VERIFIED' : item.status !== 'ACTIVE' && item.status !== 'VERIFIED' || Boolean(item.lastErrorCode))))
  const filterLabel = `${view === 'ACTIVE' ? 'Bağlı Olanlar' : 'Tümü'} · ${platformFilter === 'ALL' ? 'Tüm Platformlar' : platformDisplayName(platformFilter)} · ${filter === 'ACTIVE' ? 'Aktif Bağlantılar' : filter === 'ATTENTION' ? 'Dikkat Gerekenler' : 'Tüm Durumlar'}`
  const create = useMutation({ mutationFn: (body: object) => hubApi('/connections', { method: 'POST', headers: { 'Idempotency-Key': newIdempotencyKey() }, body: JSON.stringify(body) }), onSuccess: () => { setCreateOpen(false); setFeedback({ kind: 'success', message: 'Bağlantı oluşturuldu. Gönderilen kimlik bilgileri varsa şifreli saklandı; doğrulama isteği ayrıca başlatılmalıdır.' }); void client.invalidateQueries({ queryKey: queryKeys.connections() }) }, onError: reason => setFeedback(failureNotice(reason, 'Bağlantı oluşturulamadı.')) })
  // Only an identity that cannot be sent at all blocks the form; another format stays a warning (owner decision).
  const userAgentBlocksCreate = createPlatform === 'TRENDYOL' && userAgentNotice?.kind === 'error'
  function submitCreate(event: FormEvent<HTMLFormElement>) { event.preventDefault(); if (userAgentBlocksCreate) return; const data = new FormData(event.currentTarget); create.mutate({ displayName: data.get('displayName'), environment: createPlatform === 'SHOPIFY' || createPlatform === 'N11' || createPlatform === 'PAZARAMA' || createPlatform === 'PTTAVM' ? 'PRODUCTION' : data.get('environment'), externalStoreId: data.get('externalStoreId'), platformCode: createPlatform, apiVersion: createPlatform === 'TRENDYOL' ? 'V2' : createPlatform === 'SHOPIFY' ? '2026-10' : createPlatform === 'HEPSIBURADA' ? 'V1.0' : createPlatform === 'N11' || createPlatform === 'PAZARAMA' || createPlatform === 'PTTAVM' ? 'V1' : '1.0.0', userAgentIdentity: createPlatform === 'TRENDYOL' ? data.get('userAgentIdentity') : null, shopifyAccessToken: createPlatform === 'SHOPIFY' ? data.get('shopifyAccessToken') : null, hepsiburadaIntegratorUsername: createPlatform === 'HEPSIBURADA' ? data.get('hepsiburadaIntegratorUsername') : null, hepsiburadaServiceKey: createPlatform === 'HEPSIBURADA' ? data.get('hepsiburadaServiceKey') : null, n11AppKey: createPlatform === 'N11' ? data.get('n11AppKey') : null, n11AppSecret: createPlatform === 'N11' ? data.get('n11AppSecret') : null, pazaramaClientId: createPlatform === 'PAZARAMA' ? data.get('pazaramaClientId') : null, pazaramaClientSecret: createPlatform === 'PAZARAMA' ? data.get('pazaramaClientSecret') : null, pttAvmUsername: createPlatform === 'PTTAVM' ? data.get('pttAvmUsername') : null, pttAvmPassword: createPlatform === 'PTTAVM' ? data.get('pttAvmPassword') : null }) }
  return <section className="content f3 integrations-reference-page">
    <div className="integration-reference-heading rv-page-head"><div><p className="eyebrow">Bağlantılar</p><h1>Entegrasyonlar</h1></div><div className="integration-heading-actions"><div className="integration-filter-wrap" ref={filterWrapRef}><button type="button" className="integration-filter-button" aria-expanded={filterOpen} onClick={() => setFilterOpen(value => !value)}><UiIcon name="listSortAscending" /> Filtrele</button>{filterOpen && <div className="integration-filter-menu" role="menu" aria-label="Platform ve bağlantı durumu filtresi"><strong>Bağlantı Durumu</strong>{(['ALL', 'ACTIVE', 'ATTENTION'] as const).map(value => <button type="button" role="menuitemradio" aria-checked={filter === value} key={value} className={filter === value ? 'active' : ''} onClick={() => setFilter(value)}><i aria-hidden="true" />{value === 'ALL' ? 'Tüm Durumlar' : value === 'ACTIVE' ? 'Aktif Bağlantılar' : 'Dikkat Gerekenler'}</button>)}<strong className="integration-filter-menu-group">Platform</strong>{integrationPlatformFilters.map(value => <button type="button" role="menuitemradio" aria-checked={platformFilter === value} key={value} className={platformFilter === value ? 'active' : ''} onClick={() => setPlatformFilter(value)}><i aria-hidden="true" />{value !== 'ALL' && <PlatformSquareMark code={value} name={platformDisplayName(value)} size="sm" />}{value === 'ALL' ? 'Tüm Platformlar' : platformDisplayName(value)}</button>)}</div>}</div><button type="button" className="integration-add-button" onClick={() => setCreateOpen(true)}><UiIcon name="plus" /> Ekle</button></div></div>
    <Tabs className="integration-view-tabs rv-view-tabs" ariaLabel="Entegrasyon görünümü" value={view} onChange={nextValue => setView(nextValue as 'ALL' | 'ACTIVE')} items={[{ value: 'ALL', label: viewTabLabel('all', 'Tümü') }, { value: 'ACTIVE', label: viewTabLabel('connected', 'Bağlı Olanlar') }]} />
    {query.isLoading ? <Busy /> : query.isError ? <ErrorBox error={query.error} onRetry={() => void query.refetch()} /> : <>
      <div className="integration-filter-summary">{filterLabel}<span>{visibleConnections.length} bağlantı</span></div>
      <div className="integration-grid">{visibleConnections.map(item => <ReferenceConnectionCard item={item} onFeedback={setFeedback} onSaved={() => { void client.invalidateQueries({ queryKey: queryKeys.connections() }); void client.invalidateQueries({ queryKey: queryKeys.orders() }); void client.invalidateQueries({ queryKey: queryKeys.dashboardBootstrap() }); void client.invalidateQueries({ queryKey: queryKeys.dashboard() }) }} key={item.id} />)}</div>
      {!visibleConnections.length && <Empty>Bu filtreye uyan bağlantı bulunmuyor.</Empty>}
      {createOpen && <div className="integration-modal-backdrop" role="presentation" onMouseDown={() => setCreateOpen(false)}><DialogSurface as="form" onClose={() => setCreateOpen(false)} className="integration-modal im-sade" aria-label="Yeni bağlantı" onSubmit={submitCreate} onMouseDown={event => event.stopPropagation()}>
        <div className="integration-modal-header"><div><h2>Yeni Bağlantı</h2></div><button type="button" className="modal-close" onClick={() => setCreateOpen(false)} aria-label="Pencereyi kapat"><UiIcon name="close" /></button></div>
        <div className="im-platforms" role="radiogroup" aria-label="Platform">{(([...platformDisplayOrder, TRENDYOL_EFATURAM_CODE] as const).map(code => [code, platformDisplayNames[code]] as const)).map(([code, name]) => <button type="button" role="radio" aria-checked={createPlatform === code} key={code} className={createPlatform === code ? 'is-on' : ''} onClick={() => setCreatePlatform(code)}><img className={platformLogoClass(code)} src={platformLogoSource(code) ?? '/platforms/trendyol.webp'} alt="" aria-hidden="true" /><span>{name}</span></button>)}</div><div className="im-fields">
        <label>{createPlatform === 'HEPSIBURADA' ? 'Mağaza Adı' : 'Bağlantı Adı'}<input name="displayName" placeholder={createPlatform === 'TRENDYOL' ? 'Örn. Trendyol Canlı' : createPlatform === 'HEPSIBURADA' ? 'Hepsiburada mağaza adı' : undefined} required /></label>
        {createPlatform === 'SHOPIFY' || createPlatform === 'N11' || createPlatform === 'PAZARAMA' || createPlatform === 'PTTAVM' ? null : <label htmlFor="create-connection-environment">Ortam<PanelSelect id="create-connection-environment" name="environment" ariaLabel="Ortam" value={createEnvironment} onChange={setCreateEnvironment} options={[{ value: 'PRODUCTION', label: 'Canlı' }, { value: 'STAGE', label: 'Test Ortamı (Stage / SIT)' }]} /></label>}
        <label><FieldLabel text={createPlatform === 'TRENDYOL' ? 'Mağaza Kimliği' : createPlatform === 'SHOPIFY' ? 'Shopify Mağaza Adresi' : createPlatform === 'HEPSIBURADA' ? 'Hepsiburada Mağaza ID' : createPlatform === 'N11' ? 'N11 Mağaza Adı' : createPlatform === 'PAZARAMA' ? 'Pazarama Mağaza Adı' : createPlatform === 'PTTAVM' ? 'Mağaza ID' : 'Yerel Bağlantı Kapsamı'} helpId="im-help-store" help={createPlatform === 'PAZARAMA' ? 'Panelde bağlantıyı ayırt etmek için kullanılır; Pazarama API’si mağaza adını doğrulamaz.' : createPlatform === 'PTTAVM' ? 'PttAVM satıcı paneli › Hesap Yönetimi › Entegrasyon Bilgileri ekranındaki Mağaza ID. Yalnız rakam; PttAVM’nin test ortamı yok, bağlantı canlı mağazaya kurulur.' : createPlatform === 'N11' ? 'N11’de görünen mağaza adını yazın. Bağlantı testi API anahtarının bu mağazaya ait olduğunu kontrol eder.' : createPlatform === 'SHOPIFY' ? 'Mağaza kısa adı veya tam myshopify.com adresi kullanılabilir.' : createPlatform === 'HEPSIBURADA' ? 'Hepsiburada Entegratör Bilgileri ekranındaki mağaza ID’yi girin. SIT ve canlı bağlantılar için ayrı kayıt oluşturun.' : undefined} /><input name="externalStoreId" aria-describedby={['PAZARAMA', 'PTTAVM', 'N11', 'SHOPIFY', 'HEPSIBURADA'].includes(createPlatform) ? 'im-help-store' : undefined} placeholder={createPlatform === 'TRENDYOL' ? 'Mağaza ID' : createPlatform === 'SHOPIFY' ? 'magazaniz.myshopify.com' : createPlatform === 'HEPSIBURADA' ? 'Mağaza ID' : createPlatform === 'N11' ? 'N11’deki mağaza adınız' : createPlatform === 'PAZARAMA' ? 'Pazarama’daki mağaza adınız' : createPlatform === 'PTTAVM' ? 'Örn. 123456' : 'Ravencia - Ravencia'} inputMode={createPlatform === 'PTTAVM' ? 'numeric' : undefined} pattern={createPlatform === 'PTTAVM' ? '[0-9]+' : undefined} title={createPlatform === 'PTTAVM' ? 'Mağaza ID yalnız rakamlardan oluşur.' : undefined} onChange={event => setTrendyolSellerDraft(event.currentTarget.value)} required /></label>
        {createPlatform === 'SHOPIFY' && <label><FieldLabel text="Shopify Uygulama Tokenı" helpId="im-help-shopify-token" help="Shopify Admin API tokenı şifreli saklanır ve tekrar gösterilmez." /><input name="shopifyAccessToken" type="password" autoComplete="off" placeholder="shpat_…" aria-describedby="im-help-shopify-token" required /></label>}
        {createPlatform === 'HEPSIBURADA' && <><label><FieldLabel text="Hepsiburada Entegratör Kullanıcı Adı" helpId="im-help-hb-user" help="Partner panelinde bu mağaza için eklediğiniz Entegratör Bilgileri kullanıcı adı; Mağaza ID’sinden farklıdır. Şifreli saklanır." /><input name="hepsiburadaIntegratorUsername" autoComplete="username" defaultValue={hepsiburadaDefaultIntegratorUsername} aria-describedby="im-help-hb-user" required /></label><label><FieldLabel text="Hepsiburada Servis Anahtarı" helpId="im-help-hb-key" help="Servis anahtarı aynı entegratör kaydından alınmalıdır. Şifreli saklanır." /><input name="hepsiburadaServiceKey" type="password" autoComplete="new-password" aria-describedby="im-help-hb-key" required /></label></>}
        {createPlatform === 'PAZARAMA' && <><label><FieldLabel text="Pazarama Client ID" helpId="im-help-pz-id" help="Pazarama satıcı panelinde Hesabım → Entegrasyon Bilgileri’nden alınır. Şifreli saklanır." /><input name="pazaramaClientId" autoComplete="off" aria-describedby="im-help-pz-id" required /></label><label><FieldLabel text="Pazarama Client Secret" helpId="im-help-pz-secret" help="Şifreli saklanır, tekrar gösterilmez. Pazarama değeri yalnız bir kez gösterir; yeni anahtar üretilirse eskisi geçersiz olur." /><input name="pazaramaClientSecret" type="password" autoComplete="new-password" aria-describedby="im-help-pz-secret" required /></label></>}
        {createPlatform === 'PTTAVM' && <><label><FieldLabel text="API Kullanıcı Adı" helpId="im-help-ptt-user" help="Entegrasyon Bilgileri ekranındaki API kullanıcı adı. Şifreli saklanır." /><input name="pttAvmUsername" autoComplete="off" spellCheck={false} aria-describedby="im-help-ptt-user" required /></label><label><FieldLabel text="API Şifresi" helpId="im-help-ptt-password" help="Entegrasyon Bilgileri ekranındaki API şifresi. Şifreli saklanır, tekrar gösterilmez." /><input name="pttAvmPassword" type="password" autoComplete="new-password" aria-describedby="im-help-ptt-password" required /></label></>}
        {createPlatform === 'N11' && <><label><FieldLabel text="N11 API Anahtarı (App Key)" helpId="im-help-n11-key" help="N11 satıcı panelinde Hesabım → API Hesapları’ndan alınır. Şifreli saklanır, tekrar gösterilmez." /><input name="n11AppKey" autoComplete="off" aria-describedby="im-help-n11-key" required /></label><label><FieldLabel text="N11 API Şifresi (App Secret)" helpId="im-help-n11-secret" help="Şifreli saklanır, tekrar gösterilmez." /><input name="n11AppSecret" type="password" autoComplete="new-password" aria-describedby="im-help-n11-secret" required /></label></>}
        {createPlatform === 'TRENDYOL' && <label><FieldLabel text="User-Agent Kimliği" helpId="im-help-user-agent" help="Trendyol’un istediği biçim: “SatıcıID - FirmaAdı”, örn. 123456 - Ravencia." /><input name="userAgentIdentity" placeholder="SatıcıID - FirmaAdı" aria-invalid={userAgentNotice?.kind === 'error' || undefined} aria-describedby={userAgentNotice ? 'im-help-user-agent im-notice-user-agent' : 'im-help-user-agent'} onChange={event => setTrendyolUserAgentDraft(event.currentTarget.value)} required /><small id="im-notice-user-agent" role="status" className={userAgentNotice ? `im-field-notice is-${userAgentNotice.kind}` : 'im-field-notice'} hidden={!userAgentNotice}>{userAgentNotice?.message}</small></label>}
        </div><div className="im-foot"><button type="button" className="secondary" onClick={() => setCreateOpen(false)}>Vazgeç</button><button type="submit" className="connection-button" disabled={create.isPending || userAgentBlocksCreate} title={userAgentBlocksCreate ? userAgentNotice?.message : undefined}>{create.isPending ? 'Oluşturuluyor…' : 'Bağlantıyı Oluştur'}</button></div>
      </DialogSurface></div>}
    </>}
     {feedback && <IntegrationFeedbackToast feedback={feedback} onClose={() => setFeedback(null)} />}
     {openConnectionId && <div className="integration-settings-modal-backdrop" role="presentation" onMouseDown={closeOpenConnection}><DialogSurface as="section" onClose={closeOpenConnection} className="integration-settings-modal" aria-label="Bağlantı ayarları" onMouseDown={event => event.stopPropagation()}><IntegrationDetailWorkspace key={openConnectionId} id={openConnectionId} inline initialSection={searchParams.get('sekme') ?? undefined} initialOpenFull={searchParams.get('ac') === 'tam-uzlastirma'} onClose={closeOpenConnection} onSwitch={id => setSearchParams(current => { const next = new URLSearchParams(current); next.set('baglanti', id); next.delete('sekme'); return next }, { replace: true })} /></DialogSurface></div>}
  </section>
}

// A link to a connection's detail (a bell notice, the dashboard, an old bookmark) opens this page with that connection's window.
export function IntegrationDetailRedirect() {
  const { id = '' } = useParams()
  const [searchParams] = useSearchParams()
  return <Navigate to={notificationLinks.connection(id, searchParams.get('sekme') ?? undefined)} replace />
}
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
function SyncPolicyEditorModal({ policy, platformCode, label, intervals, overlaps, healthHelp, purpose, externalWriteBlocked, saving, running, onClose, onSave, onRunNow }: SyncPolicyEditorModalProps) {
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
  const effectiveEnabled = enabled && !externalWriteBlocked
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
  const cursorProgressLabel = ({ UNKNOWN: 'Henüz ölçülemedi', NO_DATA: 'Bu kontrolde yeni kayıt yok', CURRENT: 'İmleç ilerliyor', STALLED: 'Kayıt geliyor, imleç ilerlemedi' } as Record<string, string>)[policy.cursorProgressStatus ?? 'UNKNOWN'] ?? 'Henüz ölçülemedi'
  const cursorStalled = policy.cursorProgressStatus?.trim().toUpperCase() === 'STALLED'
  return <RrModal title={label} hint={purpose || undefined} label={`${label} ayarları`} size="md" flush locked={saving} modalClass="sync-policy-modal sp-sade" onClose={onClose}
    foot={<><button type="button" className="rr-btn sync-policy-run-now" disabled={running || externalWriteBlocked} title={externalWriteBlocked ? 'Pazaryerine yazma kapalı.' : 'Akışı beklemeden şimdi çalıştırır.'} onClick={onRunNow}>{running ? 'Başlatılıyor…' : 'Şimdi Çalıştır'}</button><span className="rr-note" /><button type="button" className="rr-btn" onClick={onClose}>Vazgeç</button><button type="submit" form={formId} className="rr-btn rr-primary" disabled={saving || externalWriteBlocked}>{saving ? 'Kaydediliyor…' : 'Ayarı Kaydet'}</button></>}>
    <form id={formId} className="sync-policy-modal-form" onSubmit={event => { event.preventDefault(); onSave({ intervalSeconds, overlapSeconds, enabled, ...(cadence?.idleKind ? { idleBackoffEnabled: idleEnabled, idleIntervalSeconds: idleValue !== cadence.idleIntervalSeconds ? idleValue : undefined } : {}) }) }}><div className="sync-policy-modal-body"><label className="sync-policy-modal-state cs-switch-row"><span><strong>Otomatik Çalışma</strong><small>{externalWriteBlocked ? 'Dış yazma kapalı olduğu için bu akış çalıştırılmaz.' : healthHelp}</small></span><em className="cs-switch-state">{effectiveEnabled ? 'Açık' : 'Kapalı'}</em><input type="checkbox" role="switch" className="cs-switch" checked={effectiveEnabled} onChange={event => setEnabled(event.target.checked)} disabled={externalWriteBlocked} /></label><div className="sync-policy-modal-fields"><label htmlFor="sync-policy-interval"><span>Kontrol Sıklığı</span><PanelSelect id="sync-policy-interval" ariaLabel="Kontrol Sıklığı" value={String(intervalSeconds)} onChange={next => setIntervalSeconds(Number(next))} disabled={externalWriteBlocked} options={[...(!availableIntervals.some(([value]) => value === intervalSeconds) ? [{ value: String(intervalSeconds), label: syncIntervalText(intervalSeconds) }] : []), ...availableIntervals.map(([value, optionLabel]) => ({ value: String(value), label: optionLabel }))]} /></label><label htmlFor="sync-policy-overlap"><span>Tekrar Payı</span><PanelSelect id="sync-policy-overlap" ariaLabel="Tekrar Payı" value={String(overlapSeconds)} onChange={next => setOverlapSeconds(Number(next))} disabled={externalWriteBlocked} options={[...(!overlaps.some(([value]) => value === overlapSeconds) ? [{ value: String(overlapSeconds), label: `${Math.round(overlapSeconds / 60)} Dakika` }] : []), ...overlaps.map(([value, optionLabel]) => ({ value: String(value), label: optionLabel }))]} /></label></div>{cadence && <p className="sync-policy-modal-cadence"><strong>{cadence.heldReason ? `Şu an çalışmıyor · ${cadence.heldReason}.` : `Şu an ${cadenceShortText(cadence.effectiveIntervalSeconds)} arayla çalışıyor${cadenceNote(cadence) ? ` · ${cadenceNote(cadence)}` : ''}.`}</strong><span>Seçilebilen aralık {cadenceShortText(cadence.minimumIntervalSeconds)} – {cadenceShortText(cadence.maximumIntervalSeconds)}; varsayılan {cadenceShortText(cadence.defaultIntervalSeconds)}. {cadence.basis}{policy.jitterSeconds > 0 ? ` Yük dağılsın diye bu bağlantının çalışma anı sabit bir payla, en çok ${cadenceShortText(policy.jitterSeconds)} kaydırılır.` : ""}</span></p>}{cadence?.idleKind && <div className="sync-policy-modal-idle"><label className="sync-policy-modal-state cs-switch-row"><span><strong>Seyrekleşme<TitleHint label="Seyrekleşme">{idleRuleText(cadence.idleKind, platformCode)}</TitleHint></strong></span><em className="cs-switch-state">{idleEnabled ? 'Açık' : 'Kapalı'}</em><input type="checkbox" role="switch" className="cs-switch" checked={idleEnabled} onChange={event => setIdleEnabled(event.target.checked)} disabled={externalWriteBlocked} /></label><div className="sync-policy-modal-fields"><label htmlFor="sync-policy-idle"><span>Seyrek Sıklık</span><PanelSelect id="sync-policy-idle" ariaLabel="Seyrek Sıklık" value={String(idleValue)} onChange={next => setIdleSeconds(Number(next))} disabled={externalWriteBlocked || !idleEnabled} options={idleChoices.map(([value, optionLabel]) => ({ value: String(value), label: optionLabel }))} /></label></div>{cadence.defaultIdleIntervalSeconds != null && <p className="sync-policy-modal-cadence"><span>Varsayılan seyrek sıklık {cadenceShortText(cadence.defaultIdleIntervalSeconds)}.</span></p>}</div>}{cursorStalled && <SyncPolicyStalledAlert cursorStagnantSince={policy.cursorStagnantSince} lastCursorAdvancedAt={policy.lastCursorAdvancedAt} />}<section className="sync-policy-modal-telemetry" aria-label="Senkronizasyon ölçümleri"><h3>Son Senkronizasyon Ölçümü</h3>{measured ? <dl><div><dt>Son Deneme</dt>{dateCell(policy.lastAttemptAt)}</div><div><dt>Son Başarılı</dt>{dateCell(policy.lastSuccessAt)}</div><div><dt>Son İmleç İlerlemesi</dt>{dateCell(policy.lastCursorAdvancedAt)}</div><div><dt>Durgunluk Takibi Başlangıcı</dt>{dateCell(policy.cursorStagnantSince)}</div><div><dt>İmleç Durumu</dt><dd>{cursorProgressLabel}</dd></div><div><dt>Süre</dt>{countCell(policy.lastDurationMs, ' ms')}</div><div><dt>Ardışık Hata</dt>{countCell(policy.consecutiveFailureCount)}</div><div><dt>API İsteği</dt>{countCell(policy.lastRequestCount)}</div><div><dt>Alınan / Değişen</dt>{pairCell(policy.lastReceivedCount, policy.lastChangedCount)}</div><div><dt>Eklenen / Güncellenen</dt>{pairCell(policy.lastInsertedCount, policy.lastUpdatedCount)}</div><div><dt>Atlanan / Hatalı</dt>{pairCell(policy.lastSkippedCount, policy.lastFailedCount)}</div><div><dt>Tekrar / HTTP 429</dt>{pairCell(policy.lastRetryCount, policy.lastRateLimitCount)}</div><div><dt>Kurtarma Aralığı</dt><dd className={recoveryGapLabel === 'Bilinmiyor' ? 'is-empty' : undefined}>{recoveryGapLabel}{policy.recoveryGapDays == null ? '' : ` · ${number(Math.round(policy.recoveryGapDays * 10) / 10)} gün`}</dd></div></dl> : <p className="cs-empty">Henüz ölçüm yok; akış ilk kez çalıştığında son çalışmanın süresi, istek ve kayıt sayıları burada görünür.</p>}</section><section className="sync-policy-modal-telemetry sync-policy-modal-backlog" aria-label="Bağlantı kuyruğu"><h3>Bağlantı Kuyruğu · Tüm Akışlar</h3>{backlogEmpty ? <p className="cs-empty">Kuyrukta iş yok; inceleme bekleyen ve son 24 saatte deneme limiti dolan iş de yok.</p> : <dl><div><dt>Açık Kuyruk İşi</dt>{countCell(policy.connectionBacklogCount)}</div><div><dt>En Eski Açık İş</dt>{dateCell(policy.connectionOldestBacklogAt)}</div><div><dt>İnceleme Bekliyor</dt>{countCell(policy.connectionManualReviewCount)}</div><div><dt>Son 24 Saatte Deneme Limiti Dolan</dt>{countCell(policy.connectionDeadJobCount24h)}</div></dl>}</section></div></form>
  </RrModal>
}
// What the finance read of each marketplace takes in; it writes nothing to the marketplace.
function financeFlowDescription(platformCode: string) {
  if (platformCode === 'HEPSIBURADA') return 'Hepsiburada’dan komisyon, kargo ve hizmet bedeli hareketleri günde birkaç kez okunur; Hepsiburada’ya hiçbir şey yazılmaz.'
  if (platformCode === 'N11') return 'N11’den komisyon ve kesinti hareketleri günde birkaç kez okunur; N11’e hiçbir şey yazılmaz.'
  if (platformCode === 'PAZARAMA') return 'Pazarama’dan son siparişlerin komisyon ve kesinti hareketleri günde birkaç kez okunur; Pazarama’ya hiçbir şey yazılmaz.'
  return 'Trendyol’dan komisyon, kargo, hizmet bedeli ve stopaj kayıtları günde birkaç kez okunur; Trendyol’a hiçbir şey yazılmaz.'
}
// Pazarama: close mapped products for sale (or reopen them) by barcode. A closed product takes no orders and no price/stock updates.
// Order notifications (webhook). Trendyol: turning them on registers the panel's address at
// Trendyol, so it is done only here, after the user confirms what will be registered.
// Hepsiburada registers by hand: the panel prepares the address and credentials and shows, once,
// the text the seller sends Hepsiburada; nothing is sent to Hepsiburada.
function InstantNotificationsPanel({ connectionId, connectionActive, platformCode }: { connectionId: string; connectionActive: boolean; platformCode: string }) {
  const hepsiburada = platformCode === 'HEPSIBURADA'
  const shopify = platformCode === 'SHOPIFY'
  const marketplaceName = shopify ? 'Shopify' : hepsiburada ? 'Hepsiburada' : 'Trendyol'
  const [setup, setSetup] = useState<WebhookSetup | null>(null)
  const [clientSecret, setClientSecret] = useState('')
  const client = useQueryClient()
  const status = useQuery({ queryKey: instantNotificationsQueryKey(connectionId), queryFn: ({ signal }) => hubApi<InstantNotificationStatus>(`/connections/${connectionId}/instant-notifications`, { signal }), staleTime: 30_000 })
  const [confirm, setConfirm] = useState<'on' | 'off' | 'restore' | 'adopt' | null>(null)
  const [feedback, setFeedback] = useState<IntegrationFeedback | null>(null)
  const change = useMutation({
    mutationFn: (on: boolean) => hubApi<InstantNotificationStatus>(`/connections/${connectionId}/instant-notifications`, on
      ? { method: 'POST', headers: { 'Idempotency-Key': newIdempotencyKey() }, ...(shopify && clientSecret.trim() ? { body: JSON.stringify({ clientSecret: clientSecret.trim() }) } : {}) }
      : { method: 'DELETE', headers: { 'Idempotency-Key': newIdempotencyKey() } }),
    onSuccess: (next, on) => {
      client.setQueryData(instantNotificationsQueryKey(connectionId), { ...next, setup: null })
      setConfirm(null)
      setSetup(on ? next.setup ?? null : null)
      setClientSecret('')
      setFeedback({ kind: 'success', message: on
        ? hepsiburada ? 'Webhook bilgileri hazırlandı. Aşağıdaki metni Hepsiburada’ya iletin; şifre yalnız şimdi gösteriliyor.' : `Webhook açıldı. ${marketplaceName} yeni siparişleri ve durum değişikliklerini artık doğrudan panele gönderecek.`
        : 'Webhook kapatıldı. Siparişler düzenli kontrolle gelmeye devam ediyor.' })
    },
    onError: reason => { setConfirm(null); setFeedback(failureNotice(reason, 'Webhook ayarı değiştirilemedi.')) }
  })
  // Hepsiburada keeps the address and password it was given: a definition closed and prepared again before
  // Hepsiburada had the new one is made the active one again, so Hepsiburada need not set it up again.
  const restore = useMutation({
    // It names the definition the window showed: the server answers 409 when it would now restore another one.
    mutationFn: () => hubApi<InstantNotificationStatus>(`/connections/${connectionId}/instant-notifications`, { method: 'POST', headers: { 'Idempotency-Key': newIdempotencyKey() }, body: JSON.stringify({ restorePrevious: true, restorePreparedAt: status.data?.previousPreparedAt ?? null }) }),
    onSuccess: next => {
      client.setQueryData(instantNotificationsQueryKey(connectionId), { ...next, setup: null })
      setConfirm(null)
      setSetup(null)
      setFeedback({ kind: 'success', message: 'Önceki tanım geri yüklendi. Hepsiburada’ya ilettiğiniz adres ve şifre yeniden geçerli.' })
    },
    onError: reason => { setConfirm(null); setFeedback(failureNotice(reason, 'Önceki tanım geri yüklenemedi.')); void status.refetch() }
  })
  // The definition a test (SIT) store was given, when Hepsiburada was asked to set that one up for the live store: it
  // moves here with its address, user and password; this connection's own unused definition is kept to restore.
  const adopt = useMutation({
    mutationFn: () => hubApi<InstantNotificationStatus>(`/connections/${connectionId}/instant-notifications`, { method: 'POST', headers: { 'Idempotency-Key': newIdempotencyKey() }, body: JSON.stringify({ adoptFromInactive: true }) }),
    onSuccess: next => {
      client.setQueryData(instantNotificationsQueryKey(connectionId), { ...next, setup: null })
      setConfirm(null)
      setSetup(null)
      setFeedback({ kind: 'success', message: 'Test mağazasının tanımı bu bağlantıya taşındı. Hepsiburada’ya ilettiğiniz adres ve şifre artık bu bağlantıya bildirim getirir.' })
    },
    onError: reason => { setConfirm(null); setFeedback(failureNotice(reason, 'Tanım taşınamadı.')) }
  })
  const busy = change.isPending || restore.isPending || adopt.isPending
  const data = status.data
  // CALLED_WHILE_OFF comes with or without an open definition: only one with an opening date is registered.
  const calledWhileOff = data?.state === 'CALLED_WHILE_OFF'
  const registered = data != null && data.state !== 'OFF' && data.state !== 'UNSUPPORTED' && !(calledWhileOff && !data.registeredAt)
  const time = (value: string | null) => value ? formatIstanbul(value, { dateStyle: 'medium', timeStyle: 'short' }) : '—'
  return <section className="panel instant-notifications-panel">
    <div className="cs-sec-head"><h3>Webhook<TitleHint label="Webhook">{hepsiburada
      ? 'Hepsiburada webhook’u talebinizle tanımlar: panel adres ve giriş bilgilerini hazırlar, siz iletirsiniz. Düzenli kontrol yedek olarak sürer.'
      : `Açıkken ${marketplaceName} yeni sipariş ve durum değişikliklerini beklemeden panele bildirir. Düzenli kontrol yedek olarak sürer.`}</TitleHint></h3></div>
    {status.isLoading && <Busy />}
    {status.isError && <ErrorBox error={status.error} onRetry={() => void status.refetch()} />}
    {data && <>
      <div className="instant-notifications-status" data-state={data.state}>
        <div><small>Durum</small><strong><i aria-hidden="true" />{instantNotificationStateLabel(data.state, platformCode)}</strong></div>
        {data.state !== 'UNSUPPORTED' && <div className="instant-notifications-actions">
        {hepsiburada && data.adoptableFrom && <button type="button" className="secondary" disabled={!connectionActive || busy} onClick={() => setConfirm('adopt')}>Test Mağazasının Tanımını Kullan</button>}
        {hepsiburada && data.previousPreparedAt && <button type="button" className="secondary" disabled={!connectionActive || busy} onClick={() => setConfirm('restore')}>Önceki Tanımı Geri Yükle</button>}
        {registered
          ? <button type="button" className="secondary" disabled={busy} onClick={() => setConfirm('off')}>Webhook’u Kapat</button>
          : <button type="button" disabled={!connectionActive || busy || !data.endpoint} title={!connectionActive ? 'Bağlantı aktif olmalı.' : !data.endpoint ? 'Panelin dışarıdan erişilen HTTPS adresi tanımlı değil.' : undefined} onClick={() => setConfirm('on')}>{hepsiburada ? 'Webhook Bilgilerini Hazırla' : 'Webhook’u Aç'}</button>}
      </div>}
      </div>
      {registered && <dl className="instant-notifications-facts">
        <div><dt>Açıldığı Tarih</dt><dd>{time(data.registeredAt)}</dd></div>
        <div><dt>Son Bildirim</dt><dd>{time(data.lastReceivedAt)}</dd></div>
        <div><dt>Son 24 Saat</dt><dd>{data.receivedLast24Hours.toLocaleString('tr-TR')} bildirim</dd></div>
        {data.lastRejectedAt && <div><dt>Son Reddedilen</dt><dd>{time(data.lastRejectedAt)}</dd></div>}
      </dl>}
      {registered && data.lastRejectedReason && !calledWhileOff && <p className="instant-notifications-message is-danger" role="alert">{data.lastRejectedReason}</p>}
      {registered && shopify && data.routeOnly && <p className="instant-notifications-message" role="note">{routeOnlyWebhookMessage}</p>}
      {data.message
        ? calledWhileOff
          // The marketplace calls an address the panel refuses: a warning, and the refusal record says the same once.
          ? <p className="instant-notifications-message is-danger" role="alert">{data.message}</p>
          : <p className="instant-notifications-message" role="status">{data.message}</p>
        : !registered && !connectionActive && data.state !== 'UNSUPPORTED' && <p className="instant-notifications-message">Webhook’u açmak için önce bağlantıyı aktif edin.</p>}
      {setup && <div className="instant-notifications-setup">
        <p>Bu metni Hepsiburada’ya (Satıcı Paneli → Yardım Merkezi → Talepler → “API ENTEGRASYON”) iletin. Şifre yeniden gösterilmez; kaybolursa webhook’u kapatıp yeniden hazırlayın.</p>
        <pre>{webhookSetupText(setup)}</pre>
        <button type="button" className="secondary" onClick={() => { void navigator.clipboard?.writeText(webhookSetupText(setup)).then(() => setFeedback({ kind: 'success', message: 'Metin kopyalandı.' })) }}>Metni Kopyala</button>
      </div>}
    </>}
    {confirm === 'on' && data && hepsiburada && <RrModal title="Webhook Bilgilerini Hazırla" desc="Panel kendi tarafında bir adres ve giriş bilgisi üretecek; Hepsiburada’ya istek gönderilmez." size="sm" locked={change.isPending} onClose={() => setConfirm(null)} foot={<><span className="rr-note" /><button type="button" className="rr-btn" disabled={change.isPending} onClick={() => setConfirm(null)}>Vazgeç</button><button type="button" className="rr-btn pri" disabled={change.isPending} onClick={() => change.mutate(true)}>{change.isPending ? 'Hazırlanıyor…' : 'Hazırla'}</button></>}>
      <ul className="instant-notifications-terms">
        <li><strong>Adres:</strong> {data.endpoint} <small>(gizli bağlantı anahtarı ve Basic Auth kullanıcı adı/şifresi panel tarafından üretilir)</small></li>
        <li><strong>Olaylar:</strong> yeni sipariş ve paket, iptal, paket bozma, kargoya verildi, teslim edildi, teslim edilemedi, adres değişikliği ve iade talepleri</li>
        <li>Hepsiburada önce test ortamında (SIT) tanımlar; test başarılı olunca canlı için aynı adımları tekrarlarsınız.</li>
        <li>İlk bildirim gelene kadar siparişler düzenli kontrolle gelmeye devam eder.</li>
      </ul>
    </RrModal>}
    {confirm === 'on' && data && shopify && <RrModal title="Webhook’u Aç" desc="Shopify’a sipariş bildirimi abonelikleri kaydedilecek." size="sm" locked={change.isPending} onClose={() => setConfirm(null)} foot={<><span className="rr-note" /><button type="button" className="rr-btn" disabled={change.isPending} onClick={() => setConfirm(null)}>Vazgeç</button><button type="button" className="rr-btn pri" disabled={change.isPending} onClick={() => change.mutate(true)}>{change.isPending ? 'Açılıyor…' : 'Webhook’u Aç'}</button></>}>
      <ul className="instant-notifications-terms">
        <li><strong>Adres:</strong> {data.endpoint} <small>(gizli bağlantı anahtarı panel tarafından üretilir)</small></li>
        <li><strong>Olaylar:</strong> sipariş oluşturuldu, güncellendi, iptal edildi, gönderildi, kısmen gönderildi ve para iadesi</li>
        <li>Bildirim yalnız hangi siparişin değiştiğini söyler; panel o siparişi mevcut Shopify bağlantısıyla yeniden okur.</li>
        <li>Shopify başarısız gönderimlerden sonra bir aboneliği kaldırırsa panel bir saat içinde yeniden oluşturur.</li>
      </ul>
      <label className="instant-notifications-secret"><FieldLabel text="Uygulama Gizli Anahtarı (İsteğe Bağlı)" helpId="shopify-webhook-secret-help" help="Girilirse panel Shopify bildirimlerinin imzasını da doğrular; önerilir. Boşsa bildirimler yalnız gizli adres ve mağaza adıyla kabul edilir. Uygulamanın API kimlik bilgilerindeki “API secret key” gerekir (API key veya Admin API token değil); yanlışsa bildirimler reddedilir. Şifreli saklanır." />
        <input type="password" autoComplete="off" value={clientSecret} onChange={event => setClientSecret(event.target.value)} placeholder="API secret key" aria-describedby="shopify-webhook-secret-help" />
      </label>
    </RrModal>}
    {confirm === 'on' && data && !hepsiburada && !shopify && <RrModal title="Webhook’u Aç" desc="Trendyol’a bir bildirim adresi kaydedilecek." size="sm" locked={change.isPending} onClose={() => setConfirm(null)} foot={<><span className="rr-note" /><button type="button" className="rr-btn" disabled={change.isPending} onClick={() => setConfirm(null)}>Vazgeç</button><button type="button" className="rr-btn rr-primary" disabled={change.isPending} onClick={() => change.mutate(true)}>{change.isPending ? 'Açılıyor…' : 'Webhook’u Aç'}</button></>}>
      <ul className="instant-notifications-terms">
        <li><strong>Adres:</strong> {data.endpoint} <small>(gizli bağlantı anahtarı ve kullanıcı adı/şifre panel tarafından üretilir)</small></li>
        <li><strong>Olaylar:</strong> tüm sipariş durumları (oluşturuldu, hazırlanıyor, faturalandı, kargoda, teslim edildi, teslim edilemedi, iptal, iade ve diğerleri)</li>
        <li><strong>Ülkeler:</strong> tüm vitrinler (Türkiye ve yurt dışı)</li>
        <li>Trendyol bildirimleri durdurursa (örneğin sunucu kapalıyken) panel bir saat içinde yeniden açar; aradaki değişiklikler düzenli kontrolle alınır.</li>
      </ul>
    </RrModal>}
    {confirm === 'off' && <RrModal title="Webhook’u Kapat" desc={hepsiburada ? "Paneldeki adres ve giriş bilgileri geçersiz olacak; Hepsiburada’dan tanımı kaldırmasını da isteyin." : `${marketplaceName}’daki bildirim kaydı silinecek.`} size="sm" locked={change.isPending} onClose={() => setConfirm(null)} foot={<><span className="rr-note" /><button type="button" className="rr-btn" disabled={change.isPending} onClick={() => setConfirm(null)}>Vazgeç</button><button type="button" className="rr-btn rr-primary" disabled={change.isPending} onClick={() => change.mutate(false)}>{change.isPending ? 'Kapatılıyor…' : 'Bildirimleri Kapat'}</button></>}>
      {hepsiburada && data?.lastReceivedAt && <p>Bu tanıma Hepsiburada’dan bildirim geliyor (son: {time(data.lastReceivedAt)}); kapatılınca Hepsiburada’nın istekleri 404 ile reddedilir.</p>}
      <p>Siparişler ve durum değişiklikleri düzenli kontrolle (2 dakikada bir) gelmeye devam eder.</p>
    </RrModal>}
    {confirm === 'restore' && data?.previousPreparedAt && <RrModal title="Önceki Tanımı Geri Yükle" desc={data.previousLastReceivedAt
      ? `Son bildirimi ${time(data.previousLastReceivedAt)} tarihinde alan tanım (${time(data.previousPreparedAt)} tarihinde hazırlanan adres ve şifre) geri yüklenecek.`
      : `${time(data.previousPreparedAt)} tarihinde hazırlanan, hiç bildirim almamış tanımın adresi ve şifresi yeniden geçerli olur.`} size="sm" locked={restore.isPending} onClose={() => setConfirm(null)} foot={<><span className="rr-note" /><button type="button" className="rr-btn" disabled={restore.isPending} onClick={() => setConfirm(null)}>Vazgeç</button><button type="button" className="rr-btn pri" disabled={restore.isPending} onClick={() => restore.mutate()}>{restore.isPending ? 'Geri Yükleniyor…' : 'Geri Yükle'}</button></>}>
      <ul className="instant-notifications-terms">
        {data.previousLastRefusedAt && <li><strong>Bu Adrese İstek Geliyor</strong> (son: {time(data.previousLastRefusedAt)}); isteği gönderenin kim olduğu doğrulanamaz. Geri yüklenince bu adrese gelen istekler kabul edilir.</li>}
        {data.previousClosedByHandAt && <li><strong>Bu tanımı {time(data.previousClosedByHandAt)} tarihinde siz kapattınız.</strong></li>}
        <li>Hepsiburada’ya ilettiğiniz bilgiler o tarihte hazırlananlarsa, Hepsiburada’nın yeniden tanımlama yapması gerekmez.</li>
        {registered && <li>Silinecek tanım: şu anki, {time(data.registeredAt)} tarihinde hazırlanan ve hiç bildirim almamış tanım; adresine gelen istekler reddedilir.</li>}
        <li>İlk bildirim gelene kadar siparişler düzenli kontrolle gelmeye devam eder.</li>
      </ul>
    </RrModal>}
    {confirm === 'adopt' && data?.adoptableFrom && <RrModal title="Test Mağazasının Tanımını Kullan" desc={`${data.adoptableFrom.connectionName} (${data.adoptableFrom.environment}) bağlantısında ${time(data.adoptableFrom.preparedAt)} tarihinde hazırlanan adres, kullanıcı adı ve şifre bu bağlantıya taşınır.`} size="sm" locked={adopt.isPending} onClose={() => setConfirm(null)} foot={<><span className="rr-note" /><button type="button" className="rr-btn" disabled={adopt.isPending} onClick={() => setConfirm(null)}>Vazgeç</button><button type="button" className="rr-btn pri" disabled={adopt.isPending} onClick={() => adopt.mutate()}>{adopt.isPending ? 'Taşınıyor…' : 'Taşı'}</button></>}>
      <ul className="instant-notifications-terms">
        <li>Hepsiburada’ya bu bilgileri ilettiyseniz, Hepsiburada’dan gelen bildirimler artık bu bağlantıya işlenir; yeniden tanımlama gerekmez.</li>
        {registered && <li>Şu anki tanım {time(data.registeredAt)} tarihinde hazırlandı ve hiç bildirim almadı; kapanır, “Önceki Tanımı Geri Yükle” ile geri alınabilir.</li>}
        <li>Test bağlantısındaki tanım oradan kalkar; test bağlantısı pasif kalır.</li>
        <li>İlk bildirim gelene kadar siparişler düzenli kontrolle gelmeye devam eder.</li>
      </ul>
    </RrModal>}
    <IntegrationFeedbackToast feedback={feedback} connectionId={connectionId} onClose={() => setFeedback(null)} />
  </section>
}
function PazaramaSaleStatusPanel({ connectionId, writesEnabled, connectionActive }: { connectionId: string; writesEnabled: boolean; connectionActive: boolean }) {
  const [barcodes, setBarcodes] = useState('')
  const [feedback, setFeedback] = useState<IntegrationFeedback | null>(null)
  const followJobs = useJobOutcomeNotice()
  const codes = barcodes.split(/[\s,;]+/).map(code => code.trim()).filter(Boolean)
  const send = useMutation({
    mutationFn: (close: boolean) => hubApi<ApiAnswer<'postConnectionsByConnectionIdSaleStatusJobs'>>(`/connections/${connectionId}/sale-status-jobs`, { method: 'POST', headers: { 'Idempotency-Key': newIdempotencyKey() }, body: JSON.stringify({ barcodes: codes, close }) }),
    onSuccess: (result, close) => {
      setFeedback({ kind: 'info', title: close ? 'Satışa Kapatma Başladı' : 'Satışa Açma Başladı', message: `${codes.length} barkod için aktarım sürüyor; sonuç gelince bildirilecek.` })
      if (result?.jobId) followJobs([{ jobId: result.jobId, platformName: 'Pazarama', what: `satışa ${close ? 'kapatma' : 'açma'}` }], { operation: 'Satışa Aç / Kapat', connectionId, platformCode: 'PAZARAMA' })
    },
    onError: reason => setFeedback(failureNotice(reason, 'Satışa açma/kapatma başlatılamadı.'))
  })
  const blocked = !writesEnabled || !connectionActive || codes.length === 0 || codes.length > 100 || send.isPending
  const [confirm, confirmDialog] = useConfirmDialog()
  const confirmAndSend = async (close: boolean) => {
    const accepted = await confirm(close
      ? { title: 'Ürünler Satışa Kapatılsın mı?', message: `${codes.length} ürün Pazarama’da satışa kapatılacak. Kapalı ürün sipariş almaz.`, confirmLabel: 'Satışa Kapat', destructive: true }
      : { title: 'Ürünler Satışa Açılsın mı?', message: `${codes.length} ürün Pazarama’da satışa açılacak.`, confirmLabel: 'Satışa Aç' })
    if (accepted) send.mutate(close)
  }
  return <section className="panel n11-price-stock-send">{confirmDialog}
    <h2>Pazarama’da Satışa Aç / Kapat<TitleHint label="Pazarama’da Satışa Aç / Kapat">Bir varyanta bağlı Pazarama barkodlarını girin; en fazla 100, boşluk, virgül veya satır sonuyla ayırın.</TitleHint></h2>
    {(!connectionActive || !writesEnabled) && <p>{!connectionActive ? 'İşlem için bağlantı aktif veya doğrulanmış olmalı.' : 'İşlem için yukarıdaki dış yazma anahtarını açın.'}</p>}
    <label>Barkodlar<textarea value={barcodes} onChange={event => setBarcodes(event.target.value)} rows={3} placeholder="Örn. 1101010103531" autoComplete="off" /></label>
    <div className="n11-price-stock-send-actions">
      <button type="button" className="secondary" disabled={blocked} onClick={() => void confirmAndSend(true)}>Satışa Kapat</button>
      <button type="button" disabled={blocked} onClick={() => void confirmAndSend(false)}>Satışa Aç</button>
    </div>
    <IntegrationFeedbackToast feedback={feedback} connectionId={connectionId} onClose={() => setFeedback(null)} />
  </section>
}
function PriceStockSendPanel({ connectionId, writesEnabled, connectionActive, platformName }: { connectionId: string; writesEnabled: boolean; connectionActive: boolean; platformName: string }) {
  const [feedback, setFeedback] = useState<IntegrationFeedback | null>(null)
  const followJobs = useJobOutcomeNotice()
  const send = useMutation({
    mutationFn: () => hubApi<ApiAnswer<'postConnectionsByConnectionIdPriceInventorySyncJobs'>>(`/connections/${connectionId}/price-inventory-sync-jobs`, { method: 'POST', headers: { 'Idempotency-Key': newIdempotencyKey() }, body: '{}' }),
    onSuccess: result => {
      setFeedback({ kind: 'info', title: `${platformName} Aktarımı Başladı`, message: 'Değişen tüm fiyat ve stoklar gönderiliyor; sonuç gelince bildirilecek.' })
      if (result?.jobId) followJobs([{ jobId: result.jobId, platformName, what: 'fiyat-stok' }], { operation: 'Fiyat ve Stok Gönder', connectionId })
    },
    onError: reason => setFeedback(failureNotice(reason, 'Fiyat-stok gönderimi başlatılamadı.'))
  })
  const blocked = !writesEnabled || !connectionActive
  const suffix = platformName === 'Pazarama' ? 'ya' : platformName === 'PttAVM' ? 'ye' : 'e'
  return <section className="panel n11-price-stock-send">
    <h2>{platformName}’{suffix} Fiyat ve Stok Gönder<TitleHint label={`${platformName}’${suffix} Fiyat ve Stok Gönder`}>Fiyatı veya stoğu değişen ürünler {platformName}’{suffix} gönderilir.</TitleHint></h2>
    {(!connectionActive || !writesEnabled) && <p>{!connectionActive ? 'Gönderim için bağlantı aktif veya doğrulanmış olmalı.' : platformName === 'Pazarama' || platformName === 'PttAVM' ? 'Gönderim için yukarıdaki dış yazma anahtarını açın.' : 'Gönderim için yukarıdaki dış yazma anahtarını ve fiyat-stok akışını açın.'}</p>}
    <div className="n11-price-stock-send-actions">
      <button type="button" disabled={blocked || send.isPending} onClick={() => send.mutate()}>{send.isPending ? 'Kuyruğa Alınıyor…' : 'Değişen Tüm Ürünleri Gönder'}</button>
    </div>
    <IntegrationFeedbackToast feedback={feedback} connectionId={connectionId} onClose={() => setFeedback(null)} />
  </section>
}
// Hepsiburada SIT certification (STAGE connection only): uploads the price and stock of the products Hepsiburada
// loaded into the SIT account (imported hbSku links with an active offer). The job's detail in İşlem Takibi shows
// the inventoryUploadId as its external id.
function HepsiburadaSitPriceStockPanel({ connectionId, connectionReady }: { connectionId: string; connectionReady: boolean }) {
  const [feedback, setFeedback] = useState<IntegrationFeedback | null>(null)
  const [jobId, setJobId] = useState<string | null>(null)
  const followJobs = useJobOutcomeNotice()
  const send = useMutation({
    mutationFn: () => hubApi<ApiAnswer<'postConnectionsByConnectionIdPriceInventorySyncJobs'>>(`/connections/${connectionId}/price-inventory-sync-jobs`, { method: 'POST', headers: { 'Idempotency-Key': newIdempotencyKey() }, body: '{}' }),
    onSuccess: result => {
      setJobId(result.jobId ?? null)
      setFeedback({ kind: 'info', title: 'Stok ve Fiyat Yüklemesi Başladı', message: 'Sonuç gelince bildirilecek. Pazaryerinin yükleme numarasını İşlem Takibi’nde görebilirsiniz.' })
      if (result.jobId) followJobs([{ jobId: result.jobId, platformName: 'Hepsiburada', what: 'stok ve fiyat yüklemesi' }], { operation: 'Stok ve Fiyat Gönder', connectionId, platformCode: 'HEPSIBURADA' })
    },
    onError: reason => setFeedback(failureNotice(reason, 'Stok ve fiyat yüklemesi başlatılamadı.'))
  })
  return <section className="panel n11-price-stock-send">
    <h2>Stok ve Fiyat Gönder (SIT)<TitleHint label="Stok ve Fiyat Gönder (SIT)">Hepsiburada SKU’su eşleşmiş, aktif teklifi olan ürünlerin fiyat ve stoğu SIT hesabına tek yüklemeyle gönderilir; her gönderim yeni bir yükleme açar.</TitleHint></h2>
    {!connectionReady && <p>Gönderim için bağlantı aktif veya doğrulanmış olmalı ve son bağlantı testi hatasız tamamlanmalı.</p>}
    <div className="n11-price-stock-send-actions">
      <button type="button" disabled={!connectionReady || send.isPending} onClick={() => send.mutate()}>{send.isPending ? 'Kuyruğa Alınıyor…' : 'Stok ve Fiyat Gönder (SIT)'}</button>
    </div>
    {jobId && <p>İşlem kimliği: <code>{jobId}</code> · <Link to="/jobs">İşlem Takibi’nde Aç</Link></p>}
    <IntegrationFeedbackToast feedback={feedback} connectionId={connectionId} onClose={() => setFeedback(null)} />
  </section>
}
function N11PublishSettingsPanel({ connectionId, displayName, version, shipmentTemplate, preparingDay }: { connectionId: string; displayName: string; version: number; shipmentTemplate: string | null | undefined; preparingDay: number | null | undefined }) {
  const client = useQueryClient()
  const [template, setTemplate] = useState(shipmentTemplate ?? '')
  const [days, setDays] = useState(String(preparingDay ?? 3))
  const [feedback, setFeedback] = useState<IntegrationFeedback | null>(null)
  const templates = useQuery({ queryKey: queryKeys.n11ShipmentTemplates(connectionId), queryFn: ({ signal }) => hubApi<string[]>(`/connections/${connectionId}/n11-shipment-templates`, { signal }), staleTime: 5 * 60_000, retry: false })
  const templateChoices = templates.data ?? []
  const parsedDays = Number(days)
  const daysValid = Number.isInteger(parsedDays) && parsedDays >= 1 && parsedDays <= 30
  const save = useMutation({
    mutationFn: () => hubApi<ApiAnswer<'patchConnectionsById'>>(`/connections/${connectionId}`, { method: 'PATCH', headers: { 'If-Match': `"v${version}"` }, body: JSON.stringify({ displayName, n11ShipmentTemplate: template.trim(), n11PreparingDay: parsedDays }) }),
    onSuccess: async result => { client.setQueryData(queryKeys.connection(connectionId), result); await client.invalidateQueries({ queryKey: queryKeys.connections() }); setFeedback({ kind: 'success', message: 'N11 ürün açma ayarları kaydedildi.' }) },
    onError: reason => setFeedback(failureNotice(reason, 'N11 ürün açma ayarları kaydedilemedi.'))
  })
  return <section className="panel n11-price-stock-send">
    <h2>N11 Ürün Açma Ayarları<TitleHint label="N11 Ürün Açma Ayarları">N11’e açılan her yeni ürüne bu kargo şablonu uygulanır. Hazırlık süresi ürün kartındaki Teslimat Süresi’nden gelir; bu değer yalnız süresi girilmemiş eski kartlarda kullanılır.</TitleHint></h2>
    <form onSubmit={event => { event.preventDefault(); if (daysValid) save.mutate() }}>
      <label>Kargo Şablonu{templateChoices.length ? <PanelSelect ariaLabel="Kargo Şablonu" value={template} onChange={setTemplate} options={[{ value: '', label: 'Şablon Seçin' }, ...(template && !templateChoices.includes(template) ? [{ value: template, label: `${template} (N11’de bulunamadı)` }] : []), ...templateChoices.map(name => ({ value: name, label: name }))]} /> : <input value={template} onChange={event => setTemplate(event.target.value)} maxLength={100} placeholder={templates.isLoading ? 'N11’deki şablonlar yükleniyor…' : 'N11 satıcı panelindeki şablon adı'} autoComplete="off" />}{templates.isError && <small className="connection-settings-field-help">N11’deki şablonlar okunamadı; adı elle yazabilirsiniz.</small>}{templates.isSuccess && !templateChoices.length && <small className="connection-settings-field-help">N11 panelinde kargo şablonu bulunamadı; önce N11’de bir şablon oluşturun.</small>}</label>
      <label>Hazırlık Süresi (Gün)<input type="number" min={1} max={30} value={days} onChange={event => setDays(event.target.value)} /></label>
      <div className="n11-price-stock-send-actions">
        <button type="submit" disabled={!daysValid || save.isPending}>{save.isPending ? 'Kaydediliyor…' : 'Ayarları Kaydet'}</button>
      </div>
    </form>
    <IntegrationFeedbackToast feedback={feedback} connectionId={connectionId} onClose={() => setFeedback(null)} />
  </section>
}
type SettingsIconName = 'info' | 'sync' | 'bell' | 'write' | 'invoice' | 'key' | 'tool' | 'percent'
const settingsIconPaths: Record<SettingsIconName, string[]> = {
  info: ['M8 7.2v3.6', 'M8 5h.01'],
  sync: ['M13 6.5A5 5 0 0 0 4 4.5L3 6', 'M3 2.5V6h3.5', 'M3 9.5a5 5 0 0 0 9 2l1-1.5', 'M13 13.5V10H9.5'],
  bell: ['M4.5 11V7a3.5 3.5 0 0 1 7 0v4l1 1.5h-9z', 'M6.8 14a1.3 1.3 0 0 0 2.4 0'],
  write: ['M3 13h3l7-7-3-3-7 7z'],
  invoice: ['M4 2.5h6l2 2V13.5H4z', 'M6 7h4', 'M6 9.5h4'],
  key: ['m7.6 8.4 5.4-5.4', 'M11 5l1.5 1.5'],
  tool: ['M10.5 2.5a3 3 0 0 0-3.4 4l-4.6 4.6 2.4 2.4 4.6-4.6a3 3 0 0 0 4-3.4l-1.8 1.8-1.6-.4-.4-1.6z'],
  percent: ['M12.5 3.5l-9 9', 'M4.5 3.5h.01', 'M4.5 5.5a1 1 0 1 0 0-2 1 1 0 0 0 0 2', 'M11.5 12.5a1 1 0 1 0 0-2 1 1 0 0 0 0 2']
}
// Section icons in the same 1.6 line weight as the status shapes.
function SettingsIcon({ name }: { name: SettingsIconName }) {
  return <svg className="cs-icon" viewBox="0 0 16 16" fill="none" stroke="currentColor" strokeWidth="1.6" strokeLinecap="round" strokeLinejoin="round" aria-hidden="true">{name === 'info' && <circle cx="8" cy="8" r="6.2" />}{name === 'key' && <circle cx="5.5" cy="10.5" r="3" />}{settingsIconPaths[name].map(path => <path key={path} d={path} />)}</svg>
}
function IntegrationDetailWorkspace({ id, inline = false, initialSection, initialOpenFull = false, onClose, onSwitch }: { id: string; inline?: boolean; initialSection?: string; initialOpenFull?: boolean; onClose?: () => void; onSwitch?: (id: string) => void }) {
  const shellBack = Boolean(useDockHost()?.phone)
  // The other connections the title can switch to (same list the integrations page shows).
  const switchable = useQuery({ ...connectionQueries.list<Connection>(), enabled: Boolean(onSwitch) })
  const switchOptions = (switchable.data?.items ?? []).filter(option => activePlatformCodes.has(option.platformCode))
  const client = useQueryClient(); const [feedback, setFeedback] = useState<IntegrationFeedback | null>(null); const [syncPolicyOpen, setSyncPolicyOpen] = useState<SyncPolicy | null>(null); const connection = useQuery({ queryKey: queryKeys.connection(id), queryFn: ({ signal }) => hubApi<ApiAnswer<'getConnectionsById'>>(`/connections/${id}`, { signal }), refetchOnMount: 'always' }); const syncPolicies = useQuery({ queryKey: queryKeys.syncPolicies(id), queryFn: ({ signal }) => hubPoll<SyncPolicy[]>(`/connections/${id}/sync-policies`, { signal }), enabled: supportsSyncPolicyManagement(connection.data?.platformCode ?? ''), refetchInterval: 30_000, refetchIntervalInBackground: false }); const capabilities = useQuery({ queryKey: queryKeys.capabilities(id), queryFn: ({ signal }) => hubApi<ApiAnswer<'getConnectionsByIdCapabilities'>>(`/connections/${id}/capabilities`, { signal }), enabled: shouldLoadConnectionCapabilities(connection.data?.platformCode) });
  useEffect(() => {
    if (!feedback) return
    const timeout = window.setTimeout(() => setFeedback(null), 5000)
    return () => window.clearTimeout(timeout)
  }, [feedback])
  // API Sağlık (PriceStockMonitorPanel) shows the master switch and the price/stock write flows: a change to them is
  // read again there, not left to its next minute poll.
  // A write switch or policy changed: the price-stock monitor and the connection's Yazma Durumu are read again.
  const invalidateWriteState = () => Promise.all([client.invalidateQueries({ queryKey: priceStockMonitorQueryKey }), client.invalidateQueries({ queryKey: queryKeys.writePermission(id) })])
  const run = useMutation({ mutationFn: (request: { path: string; body?: object; version?: number }) => hubApi<{ succeeded?: boolean; errorCode?: string; errorSummary?: string }>(request.path, { method: 'POST', headers: { 'Idempotency-Key': newIdempotencyKey(), ...(request.version ? { 'If-Match': `"v${request.version}"` } : {}) }, body: JSON.stringify(request.body ?? {}) }), onSuccess: async (result, request) => { const isConnectionTest = request.path.endsWith('/test-jobs'); if (isConnectionTest) { const platformCode = connection.data?.platformCode ?? ''; setFeedback(connectionTestFeedback(notificationPlatformName(platformCode) ?? 'Pazaryeri', result)) } else if (request.path.endsWith('/stage-test-order-jobs')) setFeedback({ kind: 'info', title: 'Test Siparişi Kuyruğa Alındı', message: 'Sonucu İşlem Takibi’nde görebilirsiniz.' }); else setFeedback({ kind: 'success', message: 'İşlem başarıyla tamamlandı.' }); const invalidations = [client.invalidateQueries({ queryKey: queryKeys.connection(id) })]; if (isConnectionTest) invalidations.push(client.invalidateQueries({ queryKey: queryKeys.capabilities(id) }), client.invalidateQueries({ queryKey: queryKeys.syncPolicies(id) }), client.invalidateQueries({ queryKey: queryKeys.writePermission(id) })); await Promise.all(invalidations) }, onError: (reason, request) => { const failure = notificationError(reason, 'İşlem tamamlanamadı.'); setFeedback({ kind: 'error', title: request.path.endsWith('/test-jobs') ? 'Bağlantı Testi Başlatılamadı' : 'Test Siparişi Oluşturulamadı', message: failure.message, context: { code: failure.code } }) } })
   const saveSyncPolicy = useMutation({ mutationFn: (request: { policy: SyncPolicy; intervalSeconds: number; overlapSeconds: number; enabled: boolean; idleBackoffEnabled?: boolean; idleIntervalSeconds?: number; closeModal?: boolean }) => hubApi<SyncPolicy>('/connections/' + id + '/sync-policies/' + request.policy.resourceType, { method: 'PUT', headers: { 'If-Match': '"v' + request.policy.version + '"' }, body: JSON.stringify({ intervalSeconds: request.intervalSeconds, overlapSeconds: request.overlapSeconds, jitterSeconds: request.policy.jitterSeconds, enabled: request.enabled, idleBackoffEnabled: request.idleBackoffEnabled ?? null, idleIntervalSeconds: request.idleIntervalSeconds ?? null }) }), onSuccess: async (saved, request) => { if (request.closeModal) setSyncPolicyOpen(null); setFeedback({ kind: 'success', message: request.closeModal ? (saved.cadence ? `Ayar kaydedildi; akış artık ${cadenceShortText(saved.cadence.effectiveIntervalSeconds)} arayla çalışıyor.` : 'Otomatik eşitleme ayarı güncellendi.') : 'Akış ' + (request.enabled ? 'açıldı.' : 'kapatıldı.') }); await Promise.all([client.invalidateQueries({ queryKey: queryKeys.syncPolicies(id) }), invalidateWriteState()]) }, onError: reason => setFeedback(failureNotice(reason, 'Eşitleme ayarı güncellenemedi.')) })
   // Starts one flow now; an already waiting or running run of it is reused.
   const runSyncPolicy = useMutation({
     mutationFn: (policy: SyncPolicy) => hubApi<ApiAnswer<'postConnectionsByIdSyncPoliciesByResourceTypeRuns'>>('/connections/' + id + '/sync-policies/' + policy.resourceType + '/runs', { method: 'POST', headers: { 'Idempotency-Key': newIdempotencyKey() } }),
     onSuccess: (_, policy) => { setFeedback({ kind: 'info', title: `${syncPolicyLabel(policy.resourceType)} Kuyruğa Alındı`, message: 'Henüz tamamlanmadı; sonucu İşlem Takibi’nde görebilirsiniz.' }); void client.invalidateQueries({ queryKey: queryKeys.jobs() }) },
     onError: reason => setFeedback(failureNotice(reason, 'Akış başlatılamadı.'))
   })
   const saveFlowGroup = useMutation({ mutationFn: (request: { policies: SyncPolicy[]; enabled: boolean; label: string }) => Promise.all(request.policies.map(policy => hubApi<SyncPolicy>('/connections/' + id + '/sync-policies/' + policy.resourceType, { method: 'PUT', headers: { 'If-Match': '"v' + policy.version + '"' }, body: JSON.stringify({ intervalSeconds: policy.intervalSeconds, overlapSeconds: policy.overlapSeconds, jitterSeconds: policy.jitterSeconds, enabled: request.enabled }) }))), onSuccess: async (_, request) => { setFeedback({ kind: 'success', message: `${request.label} ${request.enabled ? 'açıldı' : 'kapatıldı'}.` }); await Promise.all([client.invalidateQueries({ queryKey: queryKeys.syncPolicies(id) }), invalidateWriteState()]) }, onError: async reason => { setFeedback(failureNotice(reason, 'Akışlar güncellenemedi.')); await Promise.all([client.invalidateQueries({ queryKey: queryKeys.syncPolicies(id) }), invalidateWriteState()]) } })
   const saveExternalWriteGroup = useMutation({ mutationFn: (request: { policies: SyncPolicy[]; enabled: boolean }) => saveExternalWriteGroupRequest(id, request.policies, request.enabled), onSuccess: async (_, request) => { setFeedback({ kind: 'success', message: `${connection.data?.displayName ?? 'Entegrasyon'} için dış yazma grubu ${request.enabled ? 'açıldı' : 'kapatıldı'}.`, details: [{ label: 'Entegrasyon', value: `${connection.data?.platformCode ?? ''} · ${connection.data?.displayName ?? id}` }, { label: 'Grup', value: request.policies.map(policy => policy.resourceType).join(', ') }], target: { href: `/integrations/${id}`, label: 'Entegrasyona Git' } }); await Promise.all([client.invalidateQueries({ queryKey: queryKeys.syncPolicies(id) }), invalidateWriteState()]) }, onError: async reason => { setFeedback(failureNotice(reason, 'Dış yazma grubu güncellenemedi.')); await Promise.all([client.invalidateQueries({ queryKey: queryKeys.syncPolicies(id) }), invalidateWriteState()]) } })
  // Saving credentials has its own pending state (the test and other actions keep theirs). The save bumps the
  // connection's version, so both the card list and this connection are re-read; otherwise the next change on the card
  // would send the old version and get 412 (W10). The secret fields are cleared once the server took them.
  // The server checks the new keys with the connection test in the same request and keeps the connection's state (an
  // active store stays active): no Aktifleştir step after it. Keys the marketplace refused or could not check are not
  // saved over working ones; the marketplace's answer is shown. When nothing worked before they are kept, not active.
  const reloadConnection = () => Promise.all([client.invalidateQueries({ queryKey: queryKeys.connection(id) }), client.invalidateQueries({ queryKey: queryKeys.connections() }), client.invalidateQueries({ queryKey: queryKeys.capabilities(id) }), client.invalidateQueries({ queryKey: queryKeys.writePermission(id) })])
  const saveCredential = useMutation({
    mutationFn: (request: { form: HTMLFormElement; platformCode: string; version: number }) => hubApi<ApiAnswer<'putConnectionsByIdCredential'>>(`/connections/${id}/credential`, { method: 'PUT', headers: { 'Idempotency-Key': newIdempotencyKey(), 'If-Match': `"v${request.version}"` }, body: JSON.stringify(credentialRequestBody(request.platformCode, new FormData(request.form))) }),
    onSuccess: async (saved, request) => {
      request.form.reset()
      setFeedback(credentialSaveFeedback(notificationPlatformName(request.platformCode) ?? 'Pazaryeri', saved?.status))
      await reloadConnection()
    },
    onError: async (reason, request) => {
      const failure = notificationError(reason, 'Kimlik bilgisi kaydedilemedi.')
      if (failure.code === credentialSavedUnverifiedCode) request.form.reset()
      const notice = failureNotice(reason, 'Kimlik bilgisi kaydedilemedi.')
      setFeedback({ ...notice, title: credentialSaveFailureTitle(failure.code) ?? notice.title })
      if (failure.code === credentialSavedUnverifiedCode) await reloadConnection()
    }
  })
  function credential(event: FormEvent<HTMLFormElement>) {
    event.preventDefault()
    if (!connection.data || saveCredential.isPending) return
    saveCredential.mutate({ form: event.currentTarget, platformCode: connection.data.platformCode, version: connection.data.version })
  }
  const rootClass = inline ? 'integration-inline-workspace' : 'content f3'
  // Both start from the connection when it is already read, and take it before paint when it arrives (no empty name or
  // "Kapalı" switch shown first).
  const [externalWritesEnabled, setExternalWritesEnabled] = useState(() => connection.data?.externalWritesEnabled ?? false)
  const [confirm, confirmDialog] = useConfirmDialog()
  const externalWriteGroupBusy = useRef(false)
   const [displayName, setDisplayName] = useState(() => connection.data?.displayName ?? '')
  const [settingsSection, setSettingsSection] = useState(initialSection ?? 'genel')
  // Phones: the summary above the tabs is folded to one row until it is opened.
  const [summaryOpen, setSummaryOpen] = useState(false)
  // The summary's webhook row reads the same status (and cache entry) the Webhook card does.
  const webhookPlatformCode = connection.data?.platformCode
  const webhookStatus = useQuery({ queryKey: instantNotificationsQueryKey(id), queryFn: ({ signal }) => hubApi<InstantNotificationStatus>(`/connections/${id}/instant-notifications`, { signal }), staleTime: 30_000, enabled: webhookPlatformCode === 'TRENDYOL' || webhookPlatformCode === 'HEPSIBURADA' || webhookPlatformCode === 'SHOPIFY' })
  const sectionBody = useRef<HTMLDivElement>(null)
  // The picked section's tab, cut at the edge of a phone's strip, slides into view (only the strip scrolls).
  useEffect(() => {
    const strip = sectionBody.current?.querySelector<HTMLElement>('.cs-tabs')
    const tab = strip?.querySelector<HTMLElement>('[aria-selected="true"]')
    if (!strip || !tab || strip.scrollWidth <= strip.clientWidth) return
    const box = strip.getBoundingClientRect()
    const rect = tab.getBoundingClientRect()
    if (rect.left < box.left || rect.right > box.right) strip.scrollLeft += rect.left - box.left - (box.width - rect.width) / 2
  }, [settingsSection])
  const [flowFilter, setFlowFilter] = useState<'all' | 'issue' | 'wait' | 'off'>('all')
  // "Stok ve Fiyat Kontrolü" as a flow row of Kontrol Akışları (owner, 2 Dec 2026); marketplaces only.
  const fullStock = useFullStockFlow(id, isOrderMarketplacePlatform(connection.data?.platformCode ?? '') && (connection.data?.status === 'ACTIVE' || connection.data?.status === 'VERIFIED'))
  // The panel under that row opens by itself while a run needs the owner and for a deep link; the owner's own click wins for the session.
  const [fullPanelChoice, setFullPanelChoice] = useState<boolean | null>(initialOpenFull ? true : null)
  const savedExternalWrites = connection.data?.externalWritesEnabled
  useLayoutEffect(() => { if (savedExternalWrites !== undefined) setExternalWritesEnabled(savedExternalWrites) }, [savedExternalWrites])
   const savedDisplayName = connection.data?.displayName
  useLayoutEffect(() => { if (savedDisplayName !== undefined) setDisplayName(savedDisplayName) }, [savedDisplayName])
  const saveConnectionDetails = useMutation({ mutationFn: () => { if (!connection.data) throw new Error('Bağlantı bilgisi yükleniyor.'); const name = displayName.trim(); if (!name) throw new Error('Kayıt adı zorunludur.'); return hubApi<ApiAnswer<'patchConnectionsById'>>(`/connections/${id}`, { method: 'PATCH', headers: { 'If-Match': `"v${connection.data.version}"` }, body: JSON.stringify({ displayName: name }) }) }, onSuccess: async result => { setDisplayName(result.displayName); setFeedback({ kind: 'success', message: 'Kayıt adı güncellendi.' }); await client.invalidateQueries({ queryKey: queryKeys.connection(id) }); await client.invalidateQueries({ queryKey: queryKeys.connections() }) }, onError: reason => setFeedback(failureNotice(reason, 'Bağlantı bilgileri güncellenemedi.')) })
  const saveExternalWrites = useMutation({ mutationFn: (enabled: boolean) => { if (!connection.data) throw new Error('Bağlantı bilgisi yükleniyor.'); return hubApi<ApiAnswer<'patchConnectionsById'>>(`/connections/${id}`, { method: 'PATCH', headers: { 'If-Match': `"v${connection.data.version}"` }, body: JSON.stringify({ displayName: connection.data.displayName, externalWritesEnabled: enabled }) }) }, onSuccess: async (_, enabled) => { setExternalWritesEnabled(enabled); setFeedback({ kind: 'success', message: enabled ? `${connection.data?.displayName ?? 'Entegrasyon'} için dış yazma açıldı.` : `${connection.data?.displayName ?? 'Entegrasyon'} salt-okunur moda alındı; dış yazma ve bağlı otomatik akışlar kapatıldı.`, details: [{ label: 'Entegrasyon', value: `${connection.data?.platformCode ?? ''} · ${connection.data?.displayName ?? id}` }], target: { href: `/integrations/${id}`, label: 'Entegrasyona Git' } }); await client.invalidateQueries({ queryKey: queryKeys.connection(id) }); await client.invalidateQueries({ queryKey: queryKeys.capabilities(id) }); await client.invalidateQueries({ queryKey: queryKeys.connections() }); await Promise.all([client.invalidateQueries({ queryKey: queryKeys.syncPolicies(id) }), invalidateWriteState()]) }, onError: reason => setFeedback(failureNotice(reason, 'Dış yazma ayarı güncellenemedi.')) })
  const saveInvoiceCreation = useMutation({ mutationFn: (enabled: boolean) => { if (!connection.data) throw new Error('Bağlantı bilgisi yükleniyor.'); return hubApi<ApiAnswer<'patchConnectionsById'>>(`/connections/${id}`, { method: 'PATCH', headers: { 'If-Match': `"v${connection.data.version}"` }, body: JSON.stringify({ displayName: connection.data.displayName, invoiceCreationEnabled: enabled }) }) }, onSuccess: async (result, enabled) => { client.setQueryData(queryKeys.connection(id), result); setFeedback(invoiceCreationFeedback(enabled, result.invoiceCreationEnabled)); await Promise.all([client.invalidateQueries({ queryKey: queryKeys.connections() }), client.invalidateQueries({ queryKey: queryKeys.orders() }), client.invalidateQueries({ queryKey: queryKeys.invoiceWorkspaceSummary() }), client.invalidateQueries({ queryKey: queryKeys.invoiceWorkspacePage() })]) }, onError: reason => setFeedback(failureNotice(reason, 'Fatura oluşturma ayarı güncellenemedi.')) })
  if (connection.isLoading) return <div className={rootClass}><Busy /></div>; if (connection.isError || !connection.data) return <div className={rootClass}><ErrorBox error={connection.error} onRetry={() => void connection.refetch()} /></div>; const item = connection.data
  if (!activePlatformCodes.has(item.platformCode)) return <div className={rootClass}>{!shellBack && <Link to="/integrations" className="back"><UiIcon name="arrowLeft" /> Platformlar</Link>}<div className="unknown"><strong>Bağlantı aktif kapsam dışında</strong><p>Bu platform için işlem paneli henüz etkin değil. Kapsam dışı tarihsel bağlantılara işlem sunulmaz.</p></div></div>
  const stageManual = item.platformCode !== 'SHOPIFY' && item.environment === 'STAGE'; const displayEnvironment = item.platformCode === 'SHOPIFY' ? 'PRODUCTION' : item.environment; const readConnectionReady = item.status === 'ACTIVE' || item.status === 'VERIFIED'; const stageReady = stageManual && !item.lastErrorCode && readConnectionReady
   const efaturam = item.platformCode === 'TRENDYOL_EFATURAM'
   const externalWritePlatform = knownPlatformName(item.platformCode) ?? 'Trendyol'
   // Turkish case endings follow how each name is read: Hepsiburada’ya, N11’e, PttAVM’ye, Trendyol’dan, N11’den.
   const externalWriteTo = `${externalWritePlatform}’${({ Hepsiburada: 'ya', Pazarama: 'ya', N11: 'e', 'PttAVM': 'ye' } as Record<string, string>)[externalWritePlatform] ?? 'a'}`
   const externalWriteFrom = `${externalWritePlatform}’${({ N11: 'den', 'PttAVM': 'den' } as Record<string, string>)[externalWritePlatform] ?? 'dan'}`
   // Trendyol’daki, N11’deki, PttAVM’deki: the flow texts name the connection's own marketplace.
   const platformAt = `${externalWritePlatform}’${({ N11: 'deki', 'PttAVM': 'deki' } as Record<string, string>)[externalWritePlatform] ?? 'daki'}`
   // Every marketplace shows the same two groups: Automatic (price/stock the system sends on its own, PRICE_WRITE +
   // STOCK_WRITE) and Manual (what the user starts from the panel). PttAVM has no shipment or return write API, so its
   // Manual switch is its own MANUAL_WRITE policy (the price-stock and product sends started from the panel).
   const externalWriteGroups: Array<{ key: string; label: string; resourceTypes: string[]; description: string; capabilityCodes?: string[] }> = item.platformCode === 'SHOPIFY'
     ? [
         { key: 'automatic-external-writes', label: 'Otomatik Dış Yazmalar', resourceTypes: ['PRICE_WRITE', 'STOCK_WRITE'], description: 'Açıkken paneldeki fiyat ve stok değişiklikleri Shopify mağazasına gönderilir.', capabilityCodes: ['PRICE_WRITE', 'INVENTORY_WRITE'] },
         { key: 'manual-external-writes', label: 'Manuel Dış Yazmalar', resourceTypes: ['SHIPMENT_WRITE', 'RETURN_WRITE'], description: 'Kargo takip bilgisi ve iade onay/ret kararları Shopify’a gönderilir. Shopify’dan taşıyıcı etiketi alınmaz.', capabilityCodes: ['SHIPMENT_WRITE', 'RETURN_READ', 'RETURN_WRITE'] }
       ]
     : item.platformCode === 'PTTAVM'
     ? [
         { key: 'automatic-external-writes', label: 'Otomatik Dış Yazmalar', resourceTypes: ['PRICE_WRITE', 'STOCK_WRITE'], description: 'Açıkken fiyat ve stok değişiklikleri PttAVM’ye otomatik gönderilir. Kapalıyken yalnız sizin elle başlattığınız gönderimler gider; onlar için dış yazma anahtarı açık olmalıdır.' },
         { key: 'manual-external-writes', label: 'Manuel Dış Yazmalar', resourceTypes: ['MANUAL_WRITE'], description: 'Açıkken Araçlar’dan ve ürün ekranından elle başlattığınız fiyat-stok ve ürün gönderimleri PttAVM’ye gider. Kargo ve iade kararları PttAVM satıcı panelinden verilir.' }
       ]
     : item.platformCode === 'PAZARAMA'
     ? [
         { key: 'automatic-external-writes', label: 'Otomatik Dış Yazmalar', resourceTypes: ['PRICE_WRITE', 'STOCK_WRITE'], description: 'Açıkken fiyat ve stok değişiklikleri Pazarama’ya otomatik gönderilir. Kapalıyken yalnız sizin elle başlattığınız gönderimler gider; onlar için dış yazma anahtarı açık olmalıdır.' },
         { key: 'manual-external-writes', label: 'Manuel Dış Yazmalar', resourceTypes: ['SHIPMENT_WRITE', 'RETURN_WRITE'], description: 'Açıkken panelden başlattığınız sipariş, paket, iptal talebi ve iade kararları Pazarama’ya gönderilir. Kapalıyken bu işlemler Pazarama’ya aktarılmaz.' }
       ]
     : item.platformCode === 'N11'
     ? [
         { key: 'automatic-external-writes', label: 'Otomatik Dış Yazmalar', resourceTypes: ['PRICE_WRITE', 'STOCK_WRITE'], description: 'Açıkken fiyat ve stok değişiklikleri N11’e otomatik gönderilir. Kapalıyken yalnız ürün ekranından elle başlattığınız güncellemeler (Hızlı Güncelle, Platformlarda Güncelle) gider; onlar için dış yazma anahtarı açık olmalıdır.' },
         { key: 'manual-external-writes', label: 'Manuel Dış Yazmalar', resourceTypes: ['SHIPMENT_WRITE', 'RETURN_WRITE'], description: 'Açıkken panelden başlattığınız sipariş işleme alma, paket bölme ve iade onayları N11’e gönderilir. İade reddi N11 satıcı panelinden yapılır.' }
       ]
     : item.platformCode === 'HEPSIBURADA'
     ? [
         { key: 'automatic-external-writes', label: 'Otomatik Dış Yazmalar', resourceTypes: ['PRICE_WRITE', 'STOCK_WRITE'], description: 'Açıkken fiyat ve stok değişiklikleri Hepsiburada’ya otomatik gönderilir. Kapalıyken yalnız ürün ekranından elle başlattığınız güncellemeler (Hızlı Güncelle, Platformlarda Güncelle) gider; onlar için dış yazma anahtarı açık olmalıdır.', capabilityCodes: ['PRICE_WRITE', 'INVENTORY_WRITE'] },
         { key: 'manual-external-writes', label: 'Manuel Dış Yazmalar', resourceTypes: ['SHIPMENT_WRITE', 'RETURN_WRITE'], description: 'Açıkken panelden başlattığınız kargo, etiket, paket ve iade işlemleri Hepsiburada’ya gönderilir.', capabilityCodes: ['SHIPMENT_WRITE', 'RETURN_WRITE'] }
       ]
     : [
         { key: 'automatic-external-writes', label: 'Otomatik Dış Yazmalar', resourceTypes: ['PRICE_WRITE', 'STOCK_WRITE'], description: `Açıkken fiyat ve stok değişiklikleri ${externalWriteTo} otomatik gönderilir. Kapalıyken yalnız ürün ekranından elle başlattığınız güncellemeler (Hızlı Güncelle, Platformlarda Güncelle) gider; onlar için dış yazma anahtarı açık olmalıdır.` },
         { key: 'manual-external-writes', label: 'Manuel Dış Yazmalar', resourceTypes: ['SHIPMENT_WRITE', 'RETURN_WRITE'], description: `Açıkken panelden başlattığınız kargo, etiket ve iade kararları ${externalWriteTo} gönderilir.` }
       ]
  const syncPolicyCategories: Array<{ key: string; label: string; resourceTypes: string[]; kind?: 'external-write-parent'; description?: string }> = [
    { key: 'orders', label: 'Sipariş Akışları', resourceTypes: ['ORDERS', 'ORDER_RECOVERY', 'ORDER_LIFECYCLE'] },
    { key: 'returns', label: 'İade Akışları', resourceTypes: ['RETURNS', 'RETURN_LIFECYCLE'] },
    { key: 'reconciliation', label: 'Kontrol Akışları', resourceTypes: ['ORDER_RECONCILE_SHORT', 'ORDER_RECONCILE_DAILY', 'RETURN_RECONCILE_SHORT', 'RETURN_RECONCILE_DAILY', 'STOCK_RECONCILE_SHORT', 'LISTING_VERIFY'] },
     { key: 'external-writes', label: 'Dış Yazma Akışları', resourceTypes: externalWriteGroups.flatMap(group => group.resourceTypes), kind: 'external-write-parent' },
    { key: 'invoices', label: 'Faturalama Akışları', resourceTypes: ['ORDER_INVOICE_RECONCILIATION'] },
    { key: 'finance', label: 'Finans Akışları', resourceTypes: ['FINANCE'], description: financeFlowDescription(item.platformCode) },
    { key: 'reference', label: 'Referans Veri Akışları', resourceTypes: ['REFERENCE_DATA'] }
  ]
  const visibleSyncPolicies = syncPolicies.data?.filter(policy => !['PRODUCTS', 'PRODUCT_WRITE', 'PRICE_STOCK_WRITE'].includes(policy.resourceType) && supportsSyncPolicy(item.platformCode, policy.resourceType)) ?? []
  const categorizedResourceTypes = new Set(syncPolicyCategories.flatMap(category => category.resourceTypes))
  const uncategorizedSyncPolicies = visibleSyncPolicies.filter(policy => !categorizedResourceTypes.has(policy.resourceType))
   const syncPolicyGroups: Array<{ key: string; label: string; resourceTypes: string[]; kind?: 'external-write-parent'; description?: string; policies: SyncPolicy[] }> = [
     ...syncPolicyCategories.map(category => ({ ...category, policies: visibleSyncPolicies.filter(policy => category.resourceTypes.includes(policy.resourceType)) })).filter(group => (group.policies.length || group.key === 'reconciliation' && isOrderMarketplacePlatform(item.platformCode)) && !(item.platformCode === 'SHOPIFY' && group.kind === 'external-write-parent')),
     ...(uncategorizedSyncPolicies.length ? [{ key: 'other', label: 'Diğer Akışlar', resourceTypes: [], policies: uncategorizedSyncPolicies }] : [])
   ]
  const externalWriteGroupStatus = (externalGroup: typeof externalWriteGroups[number]) => {
    const policies = visibleSyncPolicies.filter(policy => externalGroup.resourceTypes.includes(policy.resourceType))
    const requiredCapabilities = externalGroup.capabilityCodes?.map(code => ({ code, capability: capabilities.data?.find(value => value.code === code) })) ?? []
    const evidence = externalWriteEvidenceState(requiredCapabilities.map(value => ({ code: value.code, ...value.capability })), externalWritePlatform, capabilities.isLoading)
    const state = externalWriteGroupState(policies, item.externalWritesEnabled, evidence.blocked, capabilities.isLoading, evidence.label)
    return { policies, evidence, state, label: syncPolicies.isLoading ? 'Yükleniyor' : syncPolicies.isError ? 'Okunamadı' : state.label }
  }
  // The master switch on marks every offer as sent too (decision B), so it carries the same warning.
  const toggleMasterSwitch = async (enabled: boolean) => {
    if (enabled && marketplace) {
      const accepted = await confirm({ title: 'Dış Yazma Ana Anahtarı Açılsın mı?', message: automaticWritesBaselineMessage(externalWriteTo), confirmLabel: 'Ana Anahtarı Aç' })
      if (!accepted) return
    }
    saveExternalWrites.mutate(enabled)
  }
  // Owner decision B: switching the automatic price/stock writes on never sends what changed while they were off.
  // One switch at a time, from the first click until the save answers (its confirmation included): a second click or
  // change event never starts a second save with the same versions. The versions are the latest the page read, taken
  // after the confirmation, so a refresh while it was open does not send a stale one.
  const toggleExternalWriteGroup = async (groupKey: string, policies: SyncPolicy[], enabled: boolean) => {
    if (externalWriteGroupBusy.current) return
    externalWriteGroupBusy.current = true
    try {
      if (enabled && groupKey === 'automatic-external-writes') {
        // Owner rule of 18 Nov 2026: the missing offers open at the panel price with the switch, sent nothing; the counts are the server's.
        const preview = await client.fetchQuery({ queryKey: panelPriceOffersQueryKey(id), queryFn: ({ signal }) => hubApi<PanelPriceOfferPreview>(panelPriceOffersPath(id), { signal }), staleTime: 0 }).catch(() => null)
        const accepted = await confirm({ title: 'Otomatik Fiyat-Stok Gönderimi Açılsın mı?', message: [automaticWritesBaselineMessage(externalWriteTo), ...panelPriceOfferNotice(preview)].join(' '), confirmLabel: 'Aç ve Sonrakileri Gönder' })
        if (!accepted) return
      }
      const latest = client.getQueryData<SyncPolicy[]>(queryKeys.syncPolicies(id))
      await saveExternalWriteGroup.mutateAsync({ policies: policies.map(policy => latest?.find(value => value.resourceType === policy.resourceType) ?? policy), enabled }).catch(() => undefined)
      await client.invalidateQueries({ queryKey: panelPriceOffersQueryKey(id) })
    } finally {
      externalWriteGroupBusy.current = false
    }
  }
  const renderExternalWriteGroup = (externalGroup: typeof externalWriteGroups[number]) => {
    const { policies, evidence, state } = externalWriteGroupStatus(externalGroup)
    return <article className={'sync-policy-row ' + (state.enabled ? 'is-enabled' : 'is-disabled') + (state.partiallyEnabled ? ' is-partial' : '')} key={externalGroup.key} data-external-write-group={externalGroup.key}><div className="sync-policy-card-summary"><strong>{externalGroup.label}<TitleHint label={externalGroup.label}>{externalGroup.description}</TitleHint></strong>{externalGroup.key === 'automatic-external-writes' ? <PanelPriceOffersLine connectionId={id} onFeedback={setFeedback} /> : null}</div><label className="sync-policy-card-switch" title={[externalGroup.label, state.label, evidence.details].filter(Boolean).join(' · ')}><span>{state.label}</span><input type="checkbox" checked={state.configuredEnabled} disabled={saveExternalWriteGroup.isPending || state.disabled} onChange={event => void toggleExternalWriteGroup(externalGroup.key, policies, event.target.checked)} aria-label={externalGroup.label + ' seçeneğini ' + (state.configuredEnabled ? 'kapat' : 'aç')} /><i aria-hidden="true" /></label></article>
  }
  const syncPolicyLabel = (resourceType: string) => ({ ORDERS: 'Sipariş Çekimi', ORDER_RECOVERY: 'Sipariş Geçmişi Taraması', ORDER_LIFECYCLE: 'Açık Sipariş Takibi', ORDER_RECONCILE_SHORT: 'Güncel Sipariş Kontrolü', ORDER_RECONCILE_DAILY: 'Geniş Sipariş Kontrolü', ORDER_INVOICE_RECONCILIATION: 'Fatura Durumu Takibi', RETURNS: 'İade Çekimi', RETURN_LIFECYCLE: 'Açık İade Takibi', RETURN_RECONCILE_SHORT: 'Güncel İade Kontrolü', RETURN_RECONCILE_DAILY: 'Geniş İade Kontrolü', STOCK_RECONCILE_SHORT: 'Bekleyen Stok ve Fiyat Gönderimi', LISTING_VERIFY: 'Yayın Kontrolü', PRICE_WRITE: 'Fiyat Gönderimleri', STOCK_WRITE: 'Stok Gönderimleri', SHIPMENT_WRITE: 'Kargo ve Etiket İşlemleri', RETURN_WRITE: 'İade Kararları', MANUAL_WRITE: 'Manuel Dış Yazmalar', REFERENCE_DATA: 'Kategori ve Marka Listeleri', ORDER_CARGO_INFO: 'Kargo Bilgisi Takibi', QUESTIONS: 'Müşteri Soruları', FINANCE: 'Cari Hesap ve Masraf Çekimi' } as Record<string, string>)[resourceType] ?? 'Diğer Akış'
  const syncPolicyIntervals: Array<[number, string]> = [[0, 'Anında'], [30, '30 saniye'], [60, '1 dakika'], [120, '2 dakika'], [180, '3 dakika'], [300, '5 dakika'], [480, '8 dakika'], [540, '9 dakika'], [600, '10 dakika'], [900, '15 dakika'], [1800, '30 dakika'], [2700, '45 dakika'], [3600, '1 saat'], [10800, '3 saat'], [21600, '6 saat'], [43200, '12 saat'], [86400, '24 saat'], [259200, '3 gün']]
  // Timing lives under the name, not in it (owner, 6 Dec 2026): the window a check reads and how often it runs.
  const syncPolicySubline = (policy: SyncPolicy) => {
    if (policy.resourceType === 'LISTING_VERIFY') return 'Her gece 03:00–06:00'
    const every = syncPolicyIntervals.find(([seconds]) => seconds === policy.intervalSeconds)?.[1]
    const window = ({ ORDER_RECONCILE_SHORT: 'Son 24 saati okur', RETURN_RECONCILE_SHORT: 'Son 24 saati okur', ORDER_RECONCILE_DAILY: 'Son 90 günü okur', RETURN_RECONCILE_DAILY: 'Son 90 günü okur', STOCK_RECONCILE_SHORT: 'Gönderilemeyenleri yeniden gönderir' } as Record<string, string>)[policy.resourceType]
    return window ? (every ? `${window} · ${every} arayla` : window) : null
  }
  const syncPolicyOverlaps: Array<[number, string]> = [[120, '2 dakika'], [300, '5 dakika'], [600, '10 dakika'], [900, '15 dakika']]
  const syncPolicyHealthHelp = (policy: SyncPolicy) => {
    const success = policy.lastSuccessAt ? `Son başarılı kontrol: ${formatDateTime(policy.lastSuccessAt)}.` : 'Henüz başarılı kontrol kaydı yok.'
    const failures = [
      (policy.lastFailedCount ?? 0) > 0 ? `Son kontrolde ${policy.lastFailedCount} kayıt güncellenemedi.` : '',
      (policy.consecutiveFailureCount ?? 0) > 0 ? `${policy.consecutiveFailureCount} ardışık akış hatası var.` : ''
    ].filter(Boolean).join(' ')
    if (!policy.enabled) return `Bu akış kapalı. ${success}`
    if (policy.healthStatus === 'PERMISSION') return 'Bu bir yazma iznidir: açıkken panelden başlatılan işlemler platforma gönderilir. Zamanlanmış bir okuma olmadığı için gecikme durumu yoktur.'
    if (policy.healthStatus === 'OFFLINE') return policy.lastSuccessAt
      ? `${success} Beklenen çalışma aralığı aşıldı; akış güncellenmedi. Pazaryeri bağlantısı açık olabilir, bu uyarı yalnızca bu akışın son çalışmasının eski olduğunu gösterir.`
      : 'Bu akış henüz başarıyla çalışmadı. İlk başarılı çalışması bekleniyor; bu durum tek başına pazaryeri bağlantısının kapalı olduğu anlamına gelmez.'
    return failures ? `${failures} ${success}` : `${success} Durum, son deneme ve kayıt hatalarına göre güncellenir.`
  }
  const syncPolicyDescription = (resourceType: string) => ({
    ORDERS: item.platformCode === 'SHOPIFY' ? 'Shopify siparişlerini ve ödeme, gönderim, iptal, iade durumlarını panele alır. İlk tarama son 3 ayı kapsar; tüm sipariş geçmişi izni yoksa Shopify son 60 günle sınırlar.' : item.platformCode === 'HEPSIBURADA' ? 'Hepsiburada siparişlerini ve paket bilgilerini panele alır; Hepsiburada’ya hiçbir şey yazmaz.' : `${platformAt} yeni ve güncellenen siparişleri panele alır; ürün, müşteri, paket ve kargo bilgilerini güncel tutar.`,
     ORDER_RECOVERY: item.platformCode === 'SHOPIFY' ? 'Shopify’ın erişime açtığı tüm sipariş geçmişini yeniden okur. Varsayılan erişim son 60 günle sınırlıdır; daha eskisi için tüm sipariş geçmişi izni gerekir.' : item.platformCode === 'HEPSIBURADA' ? 'Normal taramada kaçırılan Hepsiburada siparişlerini ve paketlerini tamamlar. Kayıtlar 10’arlı sayfalarla ve en fazla 24 saatlik tarih aralıklarıyla okunur.' : 'Normal taramada kaçırılan veya geçmiş tarihli siparişleri arayıp eksik kayıtları tamamlar.',
     ORDER_LIFECYCLE: item.platformCode === 'SHOPIFY' ? 'Açık Shopify siparişlerinin ödeme, paket, kargo ve teslimat durumlarını izler; değişiklikleri panelde günceller.' : item.platformCode === 'HEPSIBURADA' ? 'Açık Hepsiburada siparişlerinin paket ve taşıma durumlarını yeniler; her turda en fazla 25 sipariş kontrol edilir.' : 'Açık siparişlerin paket, kargo ve teslimat durumlarını izler; durum değişikliklerini panelde günceller.',
    ORDER_RECONCILE_SHORT: 'Yakın zamanda değişen siparişleri sık kontrol edip geciken veya kaçan durum değişikliklerini yakalar.',
    ORDER_RECONCILE_DAILY: item.platformCode === 'SHOPIFY' ? 'Shopify siparişlerini üç günde bir karşılaştırır; uzun süre fark kalan kayıtları yeniden kontrol eder.' : `Panel ve ${externalWritePlatform} sipariş kayıtlarını günde bir karşılaştırır; uzun süre fark kalanları düzeltme taramasına alır.`,
    ORDER_INVOICE_RECONCILIATION: item.platformCode === 'HEPSIBURADA' ? 'Hepsiburada’daki fatura bilgisini okuyarak paneldeki fatura durumunu güncel tutar.' : 'Paketlerin fatura durumunu kontrol eder; kesilen, bekleyen veya işlenemeyen faturaları güncel tutar.',
    RETURNS: item.platformCode === 'HEPSIBURADA' ? 'Hepsiburada’daki yeni ve güncellenen iade taleplerini panele alır; Hepsiburada’ya hiçbir şey yazmaz.' : `${platformAt} yeni ve güncellenen iade taleplerini panele alır; neden, ürün satırları ve işlem durumunu günceller.`,
    RETURN_LIFECYCLE: 'Açık iadelerin kargo, teslim alma, inceleme ve sonuçlanma adımlarını takip eder.',
    RETURN_RECONCILE_SHORT: 'Yakın zamanda değişen iadeleri sık kontrol edip geciken durumları yakalar.',
    RETURN_RECONCILE_DAILY: 'Uzun süre değişmeyen veya eksik kalan iade kayıtlarını günde bir yeniden doğrular.',
    STOCK_RECONCILE_SHORT: 'Gönderilemeyen ya da sonucu belirsiz kalan stok ve fiyatları 15 dakikada bir yeniden gönderir; ilk kez gidecek fiyatı göndermez. Yalnız otomatik fiyat-stok yazması açıkken çalışır.',
    LISTING_VERIFY: 'Her gece 03:00–06:00 arasında mağazadaki ürünleri okuyup paneldeki varyantların pazaryerinde durup durmadığını kontrol eder; ürün, fiyat ve stok değiştirmez.',
     PRICE_WRITE: `Paneldeki fiyat değişikliklerini ${externalWriteTo} gönderir. Kapalıysa fiyat güncellemesi gitmez.`,
     STOCK_WRITE: `Paneldeki stok değişikliklerini ${externalWriteTo} gönderir. Kapalıysa stok güncellemesi gitmez.`,
     SHIPMENT_WRITE: `Kargo firması, etiket ve paket işlemlerini ${externalWriteTo} gönderir.`,
     RETURN_WRITE: item.platformCode === 'SHOPIFY' ? 'İade kararlarını Shopify’a gönderir; yanıt gelince paneldeki iade durumu güncellenir.' : `İade kabul veya ret kararlarını doğrudan ${externalWriteTo} gönderir; yanıt gelince paneldeki iade durumu güncellenir.`,
     MANUAL_WRITE: `Panelden elle başlattığınız fiyat-stok ve ürün gönderimlerini ${externalWriteTo} gönderir. Kapalıysa gitmez.`,
     REFERENCE_DATA: `${externalWritePlatform} kategori, özellik ve katalog listelerini okuyarak eşleştirme ekranlarını güncel tutar.`
  } as Record<string, string>)[resourceType] ?? 'Bu akış, bağlantının ilgili veri veya dış yazma sürecini otomatik olarak yönetir.'
  const flowsAvailable = supportsSyncPolicyManagement(item.platformCode) && readConnectionReady
  // Flows as rows of one table, read once by syncPolicyFlowState: issues are late, partly failing or stalled flows; an
  // idle flow with nothing to follow waits; a flow held because the automatic price/stock writes are off is closed.
  const flowGroups = syncPolicyGroups.filter(group => group.kind !== 'external-write-parent').map(group => ({ ...group, rows: group.policies.map(policy => {
    const externalWriteBlocked = policy.requiresExternalWrites === true && !item.externalWritesEnabled
    const effectiveEnabled = policy.enabled && !externalWriteBlocked
    const { health, attention: issue, waiting, closed, glyph, glyphLabel } = syncPolicyFlowState(policy, effectiveEnabled)
    return { policy, label: syncPolicyLabel(policy.resourceType), externalWriteBlocked, effectiveEnabled, health, issue, waiting, closed, glyph, glyphLabel }
  }) }))
  const allFlows = flowGroups.flatMap(group => group.rows)
  type FlowRow = typeof allFlows[number]
  // The full reconciliation counts in the tab's flow health like the other flows.
  const fullFlow = flowsAvailable ? fullStock?.flow : undefined
  const extra = (test: (flow: NonNullable<typeof fullFlow>) => boolean) => fullFlow && test(fullFlow) ? 1 : 0
  const flowCounts = { all: allFlows.length + extra(() => true), ok: allFlows.filter(row => row.glyph === 'done').length + extra(flow => flow.glyph === 'done'), issue: allFlows.filter(row => row.issue).length + extra(flow => flow.issue), wait: allFlows.filter(row => row.waiting).length + extra(flow => flow.waiting), off: allFlows.filter(row => row.closed).length + extra(flow => flow.closed) }
  // The panel is a window now: it opens on a click or a deep link, never by itself (the row already shows a running or paused run).
  const fullPanelOpen = fullPanelChoice === true
  const fullFlowPasses = !!fullFlow && (flowFilter === 'all' || (flowFilter === 'issue' && fullFlow.issue) || (flowFilter === 'wait' && fullFlow.waiting) || (flowFilter === 'off' && fullFlow.closed))
  const flowShare = (count: number) => `${allFlows.length ? (count / allFlows.length) * 100 : 0}%`
  const passesFlowFilter = (row: FlowRow) => flowFilter === 'all' || (flowFilter === 'issue' && row.issue) || (flowFilter === 'wait' && row.waiting) || (flowFilter === 'off' && row.closed)
  // Dikkat İsteyenler holds exactly what the Dikkat chip and the tab badges count: late, failing or stalled flows and a
  // control waiting for the owner's approval or decision. A flow with nothing to do yet (nothing to follow, first run not
  // due) waits and is listed under Akış Durumları only.
  const attentionFlows = allFlows.filter(row => row.issue)
  const fullAttention = !!fullFlow?.issue
  const webhookSupported = item.platformCode === 'TRENDYOL' || item.platformCode === 'HEPSIBURADA' || item.platformCode === 'SHOPIFY'
  // Overview, Pazaryerine Yazma and Faturalama are the same on every marketplace; Veri Eşitleme and Mağaza ve Kimlik differ.
  const marketplace = isOrderMarketplacePlatform(item.platformCode)
  const invoiceSupported = marketplace
  // Faturalama is offered on every order marketplace, Shopify included, and the seller turns it on and off there
  // (MarketplaceInvoiceCreationPolicy accepts the switch on any marketplace connection).
  const writeSupported = marketplace || efaturam
  const writeModeSummary = externalWriteGroups.map(group => `${group.key === 'automatic-external-writes' ? 'Otomatik' : 'Manuel'}: ${externalWriteGroupStatus(group).label}`).join(' · ')
  const flowCardEmpty = !flowsAvailable ? 'Bağlantı doğrulandığında akışlar burada izlenir.' : syncPolicies.isLoading ? 'Akışlar yükleniyor…' : syncPolicies.isError ? 'Akış durumu okunamadı; Veri Eşitleme bölümünden yeniden deneyin.' : allFlows.length === 0 ? 'Bu bağlantıda izlenen akış yok.' : null
  const stageTestAvailable = stageTestOrderAvailable(item)
  const toolsAvailable = item.platformCode === 'N11' || item.platformCode === 'PAZARAMA' || item.platformCode === 'PTTAVM' || stageTestAvailable || stageManual
  const overview = <>
    <ConnectionAuthAlert item={item} detail={connectionTestHelp(item)} onTest={item.hasCredential ? () => run.mutate({ path: `/connections/${id}/test-jobs` }) : undefined} testing={run.isPending} />
    {marketplace && flowCardEmpty && <div className="cs-card"><p className="cs-label">Akış Sağlığı</p><EmptyState icon="sync" title="Akış Yok">{flowCardEmpty}</EmptyState></div>}
    {marketplace && flowCardEmpty && <div className="cs-card"><p className="cs-label">Dikkat İsteyenler</p><p className="cs-empty">{!flowsAvailable ? 'Bağlantı doğrulanmadan akış uyarısı üretilmez.' : syncPolicies.isLoading || syncPolicies.isError ? 'Akış durumu okununca dikkat isteyenler burada listelenir.' : 'Dikkat isteyen akış yok.'}</p></div>}
    {flowsAvailable && allFlows.length > 0 && <div className="cs-card"><p className="cs-label">Akış Sağlığı</p><div className="cs-health-big"><b>{flowCounts.ok} / {flowCounts.all}</b><span>Akış Güncel</span></div><div className="cs-meter" aria-hidden="true"><i className="is-ok" style={{ width: flowShare(flowCounts.ok) }} /><i className="is-warn" style={{ width: flowShare(flowCounts.issue) }} /><i className="is-rest" style={{ width: flowShare(flowCounts.wait + flowCounts.off) }} /></div><div className="cs-legend"><span><i className="is-ok" />Güncel {flowCounts.ok}</span><span><i className="is-warn" />Dikkat {flowCounts.issue}</span><span><i className="is-rest" />Bekleyen / Kapalı {flowCounts.wait + flowCounts.off}</span></div></div>}
    {flowsAvailable && allFlows.length > 0 && <div className="cs-card"><p className="cs-label">Akış Durumları</p>{allFlows.map(row => <div className="cs-issue" key={row.policy.id}><MappingStateGlyph state={row.glyph} label={row.glyphLabel} /><div><b>{row.label}</b><small>{row.health.label}{row.policy.lastSuccessAt ? <> · son başarılı <DateText value={row.policy.lastSuccessAt} /></> : null}</small></div></div>)}{fullFlow && <div className="cs-issue"><MappingStateGlyph {...fullStockFlowGlyph(fullFlow)} /><div><b>{fullStockTitleFor(fullStock?.item.schedule.frequency)}</b><small>{fullFlow.label}{fullFlow.lastSuccessAt ? <> · son başarılı <DateText value={fullFlow.lastSuccessAt} /></> : null}</small></div></div>}</div>}
    {flowsAvailable && allFlows.length > 0 && <div className="cs-card"><p className="cs-label">Dikkat İsteyenler</p>{fullFlow && fullAttention && <div className="cs-issue"><MappingStateGlyph {...fullStockFlowGlyph(fullFlow)} /><div><b>{fullStockTitleFor(fullStock?.item.schedule.frequency)}</b><small>{fullFlow.label} · {fullFlow.detail}{fullFlow.ownerAction ? ` ${fullFlow.ownerAction}` : ''}</small></div><span className="cs-issue-actions"><button type="button" className="secondary" onClick={() => { setFullPanelChoice(true); setSettingsSection('akis') }}>Kontrolü Aç</button></span></div>}{attentionFlows.length ? attentionFlows.map(row => <div className="cs-issue" key={row.policy.id}><MappingStateGlyph state={row.glyph} label={row.glyphLabel} /><div><b>{row.label}</b><small>{row.health.label}{row.policy.lastSuccessAt ? <> · son başarılı <DateText value={row.policy.lastSuccessAt} /></> : null}</small></div><span className="cs-issue-actions"><button type="button" className="secondary" onClick={() => setSyncPolicyOpen(row.policy)}>Ayarlar</button><Link className="cs-link" to="/jobs">İşlem Takibi</Link></span></div>) : fullAttention ? null : <EmptyState icon="circleCheck" title="Akış Sorunsuz">Dikkat isteyen akış yok.</EmptyState>}</div>}
  </>
  const flowTable = syncPolicies.isLoading ? <Busy text="Eşitleme ayarları yükleniyor…" /> : syncPolicies.isError ? <ErrorBox error={syncPolicies.error} onRetry={() => void syncPolicies.refetch()} /> : <>
    <div className="cs-chips">{([['all', 'Tümü', flowCounts.all], ['issue', 'Dikkat', flowCounts.issue], ['wait', 'Bekleyen', flowCounts.wait], ['off', 'Kapalı', flowCounts.off]] as const).map(([key, label, count]) => <button type="button" key={key} className={`cs-chip${flowFilter === key ? ' is-on' : ''}`} aria-pressed={flowFilter === key} onClick={() => setFlowFilter(key)}>{label}<b>{count}</b></button>)}</div>
    <div className="cs-ftable" role="table" aria-label="Veri eşitleme akışları">
      <div className="cs-frow is-head" role="row"><span role="columnheader">Akış</span><span role="columnheader">Durum</span><span role="columnheader">Son Başarılı</span><span aria-hidden="true" /></div>
      {flowGroups.map(group => { const rows = group.rows.filter(passesFlowFilter); const withFull = group.key === 'reconciliation' && fullStock != null && fullFlow != null; const showFull = withFull && fullFlowPasses; if (!rows.length && !showFull) return null; const allOn = group.policies.every(policy => policy.enabled) && (!withFull || fullFlow.enabled); return <Fragment key={group.key}>
        <div className="cs-fgroup"><b>{group.label}</b><span className="cs-count">{rows.length + (showFull ? 1 : 0)}</span><span className="cs-grow" /><button type="button" className="secondary cs-quiet" disabled={saveFlowGroup.isPending || (withFull && fullStock.saving)} onClick={() => { saveFlowGroup.mutate({ policies: group.policies, enabled: !allOn, label: group.label }); if (withFull && fullFlow.enabled === allOn && fullStock.item.automaticWritesOpen) void fullStock.setEnabled(!allOn).catch(() => setFeedback({ kind: 'error', message: 'Stok ve fiyat kontrolünün zamanlaması kaydedilemedi.' })) }}>{allOn ? 'Tümünü Kapat' : 'Tümünü Aç'}</button></div>
        {rows.map(row => <div className="cs-frow" role="row" key={row.policy.id}><button type="button" className="cs-fname" title="Çalışma sıklığı ve ayrıntılar" onClick={() => setSyncPolicyOpen(row.policy)}>{syncPolicySubline(row.policy) ? <span className="cs-fcol"><span className="cs-ftitle">{row.label}</span><span className="cs-fsub">{syncPolicySubline(row.policy)}</span></span> : row.label}</button><span className="cs-fmeta"><span className={`cs-fstate${row.issue ? ' is-warn' : ''}`}><MappingStateGlyph state={row.glyph} label={row.glyphLabel} />{row.health.label}</span><span className="cs-ftime"><DateText value={row.policy.lastSuccessAt ?? null} /></span></span><span className="cs-switch-field"><em className="cs-switch-state">{row.effectiveEnabled ? 'Açık' : 'Kapalı'}</em><input type="checkbox" role="switch" className="cs-switch" checked={row.effectiveEnabled} disabled={saveSyncPolicy.isPending || row.externalWriteBlocked} onChange={event => saveSyncPolicy.mutate({ policy: row.policy, intervalSeconds: row.policy.intervalSeconds, overlapSeconds: row.policy.overlapSeconds, enabled: event.target.checked })} aria-label={`${row.label} akışını ${row.effectiveEnabled ? 'kapat' : 'aç'}`} /></span></div>)}
        {showFull && <Suspense fallback={null}><FullStockFlowRow state={fullStock} open={fullPanelOpen} onToggle={() => setFullPanelChoice(!fullPanelOpen)} onFeedback={(kind, message) => setFeedback({ kind, message })}><Suspense fallback={null}><FullStockReconcilePanel connectionId={id} onOpenWrites={() => setSettingsSection('yaz')} onClose={() => setFullPanelChoice(false)} /></Suspense></FullStockFlowRow></Suspense>}
      </Fragment> })}
      {!allFlows.some(passesFlowFilter) && !fullFlowPasses && <EmptyState icon="sync" title="Akış Bulunamadı">Bu filtrede akış yok.</EmptyState>}
    </div>
  </>
  const settingsSections: Array<{ key: string; label: string; icon: SettingsIconName; badge?: number; node: ReactNode }> = [
    { key: 'genel', label: 'Genel Bakış', icon: 'info', badge: flowCounts.issue, node: overview },
    // The webhook sits under the data sync flows: it is one more way orders reach the panel.
    ...(flowsAvailable || webhookSupported ? [{ key: 'akis', label: 'Veri Eşitleme', icon: 'sync' as const, badge: flowCounts.issue, node: <>
      {flowsAvailable && <><div className="cs-sec-head"><h3>Veri Eşitleme Akışları<TitleHint label="Veri Eşitleme Akışları">Kapalı akış veri çekmez; açınca kaldığı yerden devam eder. Çalışma sıklığını görmek ve değiştirmek için akışın adına tıklayın.</TitleHint></h3></div>{flowTable}</>}
      {webhookSupported && <InstantNotificationsPanel connectionId={id} connectionActive={item.status === 'ACTIVE' || item.status === 'VERIFIED'} platformCode={item.platformCode} />}
    </> }] : []),
    ...(writeSupported ? [{ key: 'yaz', label: 'Pazaryerine Yazma', icon: 'write' as const, node: <>
      <section className="panel integration-detail-write-panel"><div className="integration-detail-write-heading"><div><h2>{externalWriteTo} Dış Yazma<TitleHint label={`${externalWriteTo} Dış Yazma`}>{efaturam ? 'Fatura yalnız önizlemeyi onayladığınızda, sipariş başına bir kez kesilir; otomatik oluşturulmaz. Anahtar kapalıyken E-Faturam’a fatura gönderilmez.' : `Otomatik dış yazmalar sistemin kendiliğinden gönderdiği fiyat ve stok güncellemeleri, manuel olanlar sizin panelden başlattığınız işlemlerdir. Ana anahtar kapalıyken ${externalWriteTo} hiçbir veri gönderilmez.`}</TitleHint></h2></div><span className={`integration-detail-write-status ${externalWritesEnabled ? 'is-enabled' : ''}`}>{externalWritesEnabled ? 'Açık' : 'Kapalı'}</span></div><label className="integration-write-toggle"><em className="cs-switch-state">{externalWritesEnabled ? 'Açık' : 'Kapalı'}</em><input type="checkbox" role="switch" checked={externalWritesEnabled} disabled={saveExternalWrites.isPending || !readConnectionReady} onChange={event => void toggleMasterSwitch(event.target.checked)} /><span><strong>{efaturam ? `${externalWriteTo} Dış Yazma` : 'Dış Yazma Ana Anahtarı'}</strong><small>{efaturam ? (externalWritesEnabled ? 'Açık. Onayladığınız fatura istekleri E-Faturam’a gönderilir.' : 'Kapalıyken panel E-Faturam’dan veri okur; fatura oluşturmaz.') : externalWritesEnabled ? 'Ana anahtar açık. Otomatik ve manuel yazmaları aşağıda ayrı ayrı yönetin.' : `Kapalıyken panel yalnız ${externalWriteFrom} veri çeker; otomatik ve manuel hiçbir yazma gönderilmez.`}</small></span></label></section>
      {marketplace && (syncPolicies.isLoading ? <Busy text="Dış yazma seçenekleri yükleniyor…" /> : syncPolicies.isError ? <ErrorBox error={syncPolicies.error} onRetry={() => void syncPolicies.refetch()} /> : <div className="cs-write-groups" aria-label={`${externalWritePlatform} otomatik ve manuel dış yazma seçenekleri`}>{externalWriteGroups.map(renderExternalWriteGroup)}</div>)}
      {marketplace && <WritePermissionCard connectionId={id} />}
    </> }] : []),
    ...(invoiceSupported ? [{ key: 'fatura', label: 'Faturalama', icon: 'invoice' as const, node: <section className="panel integration-detail-write-panel invoice-creation-setting-panel" aria-labelledby="invoice-creation-setting-title"><div className="integration-detail-write-heading"><div><p className="eyebrow">Faturalama</p><h2 id="invoice-creation-setting-title">Fatura Oluşturma<TitleHint label="Fatura Oluşturma">Bu ayar yalnızca {item.displayName} bağlantısındaki siparişleri etkiler: açıkken bu siparişler için fatura kesilebilir, kapalıyken kesilmez.</TitleHint></h2></div><span className={`integration-detail-write-status ${item.invoiceCreationEnabled ? 'is-enabled' : ''}`}>{item.invoiceCreationEnabled ? 'Açık' : 'Kapalı'}</span></div><label className="integration-write-toggle"><em className="cs-switch-state">{item.invoiceCreationEnabled ? 'Açık' : 'Kapalı'}</em><input type="checkbox" role="switch" checked={item.invoiceCreationEnabled} disabled={saveInvoiceCreation.isPending} onChange={event => saveInvoiceCreation.mutate(event.target.checked)} /><span><strong>Bu Bağlantıda Fatura Oluşturma</strong><small>{item.invoiceCreationEnabled ? 'Fatura oluşturma ve yeni fatura takip kaydı açma kullanılabilir.' : 'Kapalıyken fatura oluşturma düğmeleri pasif olur ve bekleyen gönderimler durdurulur. Mevcut fatura kayıtları ve yüklenmiş belgeler etkilenmez.'}</small></span></label></section> }] : []),
    { key: 'magaza', label: 'Mağaza ve Kimlik', icon: 'key', node: <>{item.platformCode === 'TRENDYOL_EFATURAM' && <article className="panel"><h2>E-Faturam Hesap Yetkisi<TitleHint label="E-Faturam Hesap Yetkisi">Faturalar, bağlı bireysel E-Faturam hesabının oturumuyla kesilir. Firma ve kullanıcı kimliği panelde gösterilmez, ayar olarak saklanmaz.</TitleHint></h2><div className="card-list"><div className="record-card"><span><strong>Belge Türü</strong><small>Kurumsal ve E-Fatura mükellefi: TEMELFATURA; diğer siparişler: EARSIVFATURA</small></span><Badge value="AUTO" /></div><div className="record-card"><span><strong>İnternet Satışı Ek Alanları</strong><small>Kullanıcı ayarı değildir; gerekli olduğunda Trendyol siparişi ve resmî kargo kataloğundan otomatik hazırlanır.</small></span><Badge value="AUTO" /></div></div></article>}
        <section className="cs-form-card"><div className="cs-form-head"><h3>Mağaza Bilgileri{item.platformCode === 'HEPSIBURADA' ? <TitleHint label="Mağaza Bilgileri">Mağaza adını güncelleyin. Bağlantı testi önce entegratör kullanıcı adını, olmazsa Mağaza ID’sini dener; çalışan değer şifreli saklanır.</TitleHint> : null}</h3><p>Kayıt adı kartlarda ve bağlantı başlığında görünür. Ortam ve mağaza kimliği bağlantı eklenirken belirlenir.</p></div><form onSubmit={event => { event.preventDefault(); saveConnectionDetails.mutate() }}><div className="cs-form-grid"><label><FieldLabel text={item.platformCode === 'HEPSIBURADA' ? 'Mağaza Adı' : 'Kayıt Adı'} helpId={item.platformCode !== 'HEPSIBURADA' ? `connection-help-name-${id}` : undefined} help={item.platformCode !== 'HEPSIBURADA' ? 'Kayıt adı kartlarda ve bağlantı başlığında gösterilir.' : undefined} /><input value={displayName} onChange={event => setDisplayName(event.target.value)} autoComplete="off" aria-describedby={item.platformCode !== 'HEPSIBURADA' ? `connection-help-name-${id}` : undefined} required /></label><label><FieldLabel text={item.platformCode === 'TRENDYOL_EFATURAM' ? 'VKN / TCKN' : item.platformCode === 'SHOPIFY' ? 'Shopify Mağaza Adresi' : item.platformCode === 'HEPSIBURADA' ? 'Hepsiburada Mağaza ID' : item.platformCode === 'N11' ? 'N11 Mağaza Adı' : item.platformCode === 'PAZARAMA' ? 'Pazarama Mağaza Adı' : item.platformCode === 'PTTAVM' ? 'PttAVM Mağaza ID' : 'Mağaza Kimliği (Seller ID)'} helpId={`connection-scope-locked-${id}`} help={<>Ortam ve mağaza bağlantı eklenirken belirlenir, sonradan değiştirilemez. Başka bir mağaza ya da ortam için <Link to="/integrations?yeni=1" onClick={() => onClose?.()}>Yeni Bağlantı Ekleyin</Link>.</>} /><input value={item.platformCode === 'SHOPIFY' ? shopifyStoreDisplayName(item.externalStoreId) : item.externalStoreId} readOnly aria-describedby={`connection-scope-locked-${id}`} /></label></div><div className="cs-form-foot"><button disabled={saveConnectionDetails.isPending}>{saveConnectionDetails.isPending ? 'Kaydediliyor…' : 'Adı Kaydet'}</button></div></form></section><form className="cs-form-card" onSubmit={credential}><div className="cs-form-head"><h3>{item.platformCode === 'SHOPIFY' ? 'Shopify Uygulama Yetkisi' : item.platformCode === 'HEPSIBURADA' ? 'Hepsiburada Servis Kimlik Bilgileri' : item.platformCode === 'TRENDYOL_EFATURAM' ? 'Hesap Bilgileri' : 'API Bilgileri'}</h3><p>Değerler şifreli saklanır; kaydedildikten sonra tekrar gösterilmez.</p></div><div className="cs-form-grid">{item.platformCode === 'TRENDYOL_EFATURAM' ? <><label><FieldLabel text="Hesap E-Postası" helpId={`connection-help-efaturam-email-${id}`} help="E-posta ve parola yalnız şifreli olarak saklanır ve tekrar gösterilmez." /><input name="email" type="email" autoComplete="username" aria-describedby={`connection-help-efaturam-email-${id}`} required /></label><label><FieldLabel text="Hesap Parolası" helpId={`connection-help-efaturam-password-${id}`} help="E-posta ve parola yalnız şifreli olarak saklanır ve tekrar gösterilmez." /><input name="password" type="password" autoComplete="new-password" placeholder={item.hasCredential ? '••••••••••••' : undefined} aria-describedby={`connection-help-efaturam-password-${id}`} required /></label></> : item.platformCode === 'SHOPIFY' ? <><label><FieldLabel text="Shopify Uygulama Tokenı" helpId={`connection-help-shopify-token-${id}`} help="Gerekli izinler: read_products, read_inventory, read_orders, read_locations; yazma için write_products, write_inventory, read/write_publications, read/write_returns ve fulfillment izinleri; mağaza kullanıcısında fulfill_and_ship_orders yetkisi de olmalı. İzin ekledikten sonra mağazayı yeniden yetkilendirip yeni tokenı kaydedin ve bağlantıyı test edin. Token şifreli saklanır, tekrar gösterilmez." /><input name="shopifyAccessToken" type="password" autoComplete="off" placeholder={item.hasCredential ? '••••••••••••' : 'shpat_…'} aria-describedby={`connection-help-shopify-token-${id}`} required /></label></> : item.platformCode === 'HEPSIBURADA' ? <><label>Hepsiburada Entegratör Kullanıcı Adı<input name="hepsiburadaIntegratorUsername" autoComplete="username" defaultValue={hepsiburadaDefaultIntegratorUsername} required /></label><label>Hepsiburada Servis Anahtarı<input name="hepsiburadaServiceKey" type="password" autoComplete="new-password" placeholder={item.hasCredential ? '••••••••••••' : undefined} required /></label></> : <><label>{item.platformCode === 'N11' ? 'N11 API Anahtarı (App Key)' : item.platformCode === 'PAZARAMA' ? 'Pazarama Client ID' : item.platformCode === 'PTTAVM' ? 'PttAVM API Kullanıcı Adı' : 'API Key'}<input name="apiKey" type="text" autoComplete="off" spellCheck={false} placeholder={item.hasCredential ? 'Kayıtlı anahtarı değiştirmek için yazın' : undefined} required /></label><label>{item.platformCode === 'N11' ? 'N11 API Şifresi (App Secret)' : item.platformCode === 'PAZARAMA' ? 'Pazarama Client Secret' : item.platformCode === 'PTTAVM' ? 'PttAVM API Şifresi' : 'API Secret'}<input name="apiSecret" type="password" autoComplete="new-password" placeholder={item.hasCredential ? '••••••••••••' : undefined} required /></label></>}</div><div className="cs-form-foot"><button type="button" className="secondary" disabled={!item.hasCredential || run.isPending || saveCredential.isPending} onClick={() => run.mutate({ path: `/connections/${id}/test-jobs` })}>Bağlantıyı Test Et</button><button disabled={saveCredential.isPending}>{saveCredential.isPending ? 'Kaydediliyor…' : 'Şifreli Kaydet'}</button></div></form></> },
    ...(toolsAvailable ? [{ key: 'arac', label: 'Araçlar', icon: 'tool' as const, node: <>{item.platformCode === 'N11' && <N11PublishSettingsPanel key={item.version} connectionId={id} displayName={item.displayName} version={item.version} shipmentTemplate={item.n11ShipmentTemplate} preparingDay={item.n11PreparingDay} />}
        {item.platformCode === 'N11' && <PriceStockSendPanel connectionId={id} writesEnabled={externalWritesEnabled} connectionActive={item.status === 'ACTIVE' || item.status === 'VERIFIED'} platformName="N11" />}
        {item.platformCode === 'PAZARAMA' && <PazaramaSaleStatusPanel connectionId={id} writesEnabled={externalWritesEnabled} connectionActive={item.status === 'ACTIVE' || item.status === 'VERIFIED'} />}
        {item.platformCode === 'PAZARAMA' && <PriceStockSendPanel connectionId={id} writesEnabled={externalWritesEnabled} connectionActive={item.status === 'ACTIVE' || item.status === 'VERIFIED'} platformName="Pazarama" />}
        {item.platformCode === 'PTTAVM' && <PriceStockSendPanel connectionId={id} writesEnabled={externalWritesEnabled} connectionActive={item.status === 'ACTIVE' || item.status === 'VERIFIED'} platformName="PttAVM" />}
        {item.platformCode === 'HEPSIBURADA' && item.environment === 'STAGE' && <HepsiburadaSitPriceStockPanel connectionId={id} connectionReady={stageReady} />}
        {stageTestAvailable && <div className="panel"><h2>Test Ortamında Yeni Sipariş<TitleHint label="Test Ortamında Yeni Sipariş">Yalnız test ortamında, pazaryerinde tek seferlik deneme siparişi açar; numarası İşlem Takibi’nde görünür. Hepsiburada’da SKU’su bağlı yayındaki ya da SIT hesabından aktarılmış aktif bir ürün kullanılır.</TitleHint></h2><button type="button" disabled={!item.hasCredential || run.isPending} onClick={() => run.mutate({ path: `/connections/${id}/stage-test-order-jobs` })}>{run.isPending ? 'Kuyruğa Alınıyor…' : 'Test Siparişi Oluştur'}</button></div>}
        {stageManual && <div className="panel"><h2>Test Ortamı İşlem Durumu</h2><p>Elle yapılan denemeler bağlantıyı, kayıtlı API bilgilerini, girilen değerleri, tekrar korumasını ve pazaryerinin yanıtını denetler.</p><p>Teknik ayrıntılı hata kayıtları İşlem Takibi’nde tutulur.</p></div>}</> }] : [])
  ]
  const activeSection = settingsSections.find(section => section.key === settingsSection) ?? settingsSections[0]
  const metaLine = `${connectionEnvironmentLabel(item.platformCode, displayEnvironment)} · ${efaturam ? 'Yerel kapsam' : `Mağaza ${item.externalStoreId}`} · API ${item.apiVersion}`
  const lastSyncAt = visibleSyncPolicies.reduce<string | null>((latest, policy) => policy.lastSuccessAt && (!latest || new Date(policy.lastSuccessAt).getTime() > new Date(latest).getTime()) ? policy.lastSuccessAt : latest, null)
  const webhookFact = !webhookSupported ? null : webhookStatus.isLoading ? 'Okunuyor…' : webhookStatus.isError || !webhookStatus.data ? 'Okunamadı' : instantNotificationStateLabel(webhookStatus.data.state, item.platformCode)
  const storeFact = efaturam ? 'Yerel kapsam' : item.platformCode === 'SHOPIFY' ? shopifyStoreDisplayName(item.externalStoreId) : item.externalStoreId
  // A value too long for the line beside its label (a date, a store address) goes under the label.
  const summaryFacts: Array<{ key: string; label: string; value: ReactNode; note?: ReactNode; stacked?: boolean }> = [
    { key: 'durum', label: 'Durum', value: <span className="cs-fact-state"><MappingStateGlyph state={readConnectionReady ? 'done' : 'none'} />{connectionStatusLabel(item.status) ?? titleTr(statusLabel(item.status))}</span> },
    { key: 'ortam', label: 'Ortam', value: connectionEnvironmentLabel(item.platformCode, displayEnvironment) },
    { key: 'magaza', label: efaturam ? 'Kapsam' : item.platformCode === 'N11' || item.platformCode === 'PAZARAMA' ? 'Mağaza Adı' : 'Mağaza Kimliği', value: storeFact, stacked: storeFact.length > 16 },
    { key: 'kimlik', label: 'Kimlik Bilgisi', value: credentialLabel(item), note: item.lastErrorCode || !item.hasCredential ? credentialHelp(item) : undefined },
    { key: 'test', label: 'Son Doğrulama', value: <DateText value={item.lastTestedAt} />, stacked: true, note: item.lastErrorCode ? connectionTestHelp(item) : undefined },
    ...(marketplace ? [{ key: 'senkron', label: 'Son Senkronizasyon', value: <DateText value={lastSyncAt} />, stacked: true }] : []),
    ...(webhookFact ? [{ key: 'webhook', label: 'Webhook', value: webhookFact, stacked: webhookFact.length > 16 }] : []),
    { key: 'yazma', label: stageManual ? 'Test Ortamı İşlemleri' : 'Pazaryerine Yazma', value: stageManual ? stageReady ? 'Hazır' : 'Bloke' : item.externalWritesEnabled ? 'Açık' : 'Kapalı', note: stageManual ? stageReady ? 'Manuel denemeler doğrulamalarla çalışır.' : 'Bağlantı testi düzeltilmeden işlem başlatılmaz.' : marketplace ? writeModeSummary : 'Ana anahtar ve bağlantı anahtarıyla korunur.' }
  ]
  const summary = <aside className={`cs-summary${summaryOpen ? ' is-open' : ''}`} aria-label="Bağlantı özeti">
    <button type="button" className="cs-summary-toggle" aria-expanded={summaryOpen} aria-controls={`cs-summary-body-${id}`} onClick={() => setSummaryOpen(open => !open)}><span>Bağlantı Özeti</span><UiIcon name="chevronDown" /></button>
    <div className="cs-summary-body" id={`cs-summary-body-${id}`}>
      <p className="cs-label">Bağlantı Özeti</p>
      <dl className="cs-facts">{summaryFacts.map(fact => <div key={fact.key} data-fact={fact.key} data-stacked={fact.stacked ? '' : undefined}><dt>{fact.label}</dt><dd>{fact.value}</dd>{fact.note ? <small>{fact.note}</small> : null}</div>)}</dl>
      <div className="cs-quick">
        {item.hasCredential && <button type="button" className="secondary" disabled={run.isPending || saveCredential.isPending} onClick={() => run.mutate({ path: `/connections/${id}/test-jobs` })}>{run.isPending ? 'Test Ediliyor…' : 'Bağlantıyı Test Et'}</button>}
        {item.hasCredential && item.platformCode === 'PTTAVM' && <PttAvmRestProbeButton connectionId={id} />}
        {webhookSupported && activeSection.key !== 'akis' && <button type="button" className="secondary" onClick={() => { setSettingsSection('akis'); setSummaryOpen(false) }}>Webhook Ayarları</button>}
        
      </div>
    </div>
  </aside>
    return <div className={`${rootClass} cs-workspace${inline ? ' is-inline' : ''}`}>
    <header className="cs-head">{!inline && !shellBack && <Link to="/integrations" className="cs-back"><UiIcon name="arrowLeft" /> Platformlar</Link>}<img className={`cs-logo ${platformLogoClass(item.platformCode)}`} src={platformLogoSource(item.platformCode) ?? '/platforms/trendyol.webp'} alt="" aria-hidden="true" /><div className="cs-head-copy"><div className="cs-title-line">{onSwitch && switchOptions.length > 1 ? <PanelSelect className="cs-title-switch" ariaLabel="Bağlantıyı değiştir" width={240} triggerLabel={<span className="cs-title-stack"><h2>{connectionTitle(item.platformCode, item.displayName)}</h2>{switchOptions.filter(option => option.id !== item.id).map(option => <h2 key={option.id} className="cs-title-ghost" aria-hidden="true">{connectionTitle(option.platformCode, option.displayName)}</h2>)}</span>} value={item.id} onChange={onSwitch} options={switchOptions.map(option => ({ value: option.id, label: `${connectionTitle(option.platformCode, option.displayName)}${option.environment === 'STAGE' ? ' · Test' : ''}` }))} /> : <h2>{connectionTitle(item.platformCode, item.displayName)}</h2>}<span className="cs-tags-row"><span className={`cs-tag${readConnectionReady ? ' is-on' : ''}`}><MappingStateGlyph state={readConnectionReady ? 'done' : 'none'} />{connectionStatusLabel(item.status) ?? titleTr(statusLabel(item.status))}</span><span className="cs-tag">{stageManual ? 'Manuel Akış' : 'Canlı Akış'}</span></span></div><p>{metaLine}</p></div><span className="cs-grow" />{onClose && <button type="button" className="cs-close" onClick={onClose} aria-label="Bağlantı ayarlarını kapat"><UiIcon name="close" /></button>}</header>
    <div className="cs-layout">{summary}<div className="cs-body" ref={sectionBody}><Tabs className="rv-view-tabs cs-tabs" ariaLabel="Ayar bölümleri" value={activeSection.key} onChange={setSettingsSection} items={settingsSections.map(section => ({ value: section.key, label: <><SettingsIcon name={section.icon} /><span className="rv-tab-text" data-text={section.label}>{section.label}</span>{section.badge ? <span className="rv-tab-count is-warn">{section.badge}</span> : null}</> }))} /><section className="cs-pane" key={activeSection.key}>{activeSection.node}</section></div></div>
    {syncPolicyOpen && <SyncPolicyEditorModal policy={syncPolicyOpen} platformCode={item.platformCode} label={syncPolicyLabel(syncPolicyOpen.resourceType)} intervals={syncPolicyIntervals} overlaps={syncPolicyOverlaps} healthHelp={syncPolicyHealthHelp(syncPolicyOpen)} purpose={syncPolicyDescription(syncPolicyOpen.resourceType)} externalWriteBlocked={syncPolicyOpen.requiresExternalWrites === true && !item.externalWritesEnabled} saving={saveSyncPolicy.isPending} running={runSyncPolicy.isPending} onClose={() => setSyncPolicyOpen(null)} onSave={values => saveSyncPolicy.mutate({ policy: syncPolicyOpen, ...values, closeModal: true })} onRunNow={() => runSyncPolicy.mutate(syncPolicyOpen)} />}
    <IntegrationFeedbackToast feedback={feedback} connectionId={id} onClose={() => setFeedback(null)} />
    {confirmDialog}
  </div>

}
export function IntegrationDetailPage() {
  const { id = '' } = useParams()
  const [searchParams] = useSearchParams()
  useBackTarget({ to: '/integrations', label: 'Platformlar' })
  return <IntegrationDetailWorkspace id={id} initialOpenFull={searchParams.get('ac') === 'tam-uzlastirma'} />
}
