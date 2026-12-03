import type { ApiAnswer } from '../../../shared/api/api-answer'
import { useMemo } from 'react'
import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query'
import { hubApi, hubPoll } from '../../../shared/api'
import { useConfirmDialog } from '../../../shared/components'
import { newIdempotencyKey } from '../../../shared/idempotency'
import { failureNotice } from '../../../shared/notifications'
import { formatDateTime } from '../../../shared/format-date'
import type { StatusExtras } from '../../dashboard/IntegrationStatusPanel'
import type { IntegrationFeedback } from '../shared'
import { connectionProblems, useProblemCounts } from '../../operations/problem-counts'
import { orderSourceHint, priceStockMonitorQueryKey, priceStockWriteState, relativeAgeText, type PriceStockConnectionMonitor } from './integration-helpers'
import './price-stock-monitor.css'
import { queryKeys } from '../../../shared/api/query-keys'

const writeOffHint = 'Otomatik fiyat ve stok gönderimi bu bağlantıda kapalı. Bu bir ayardır, hata değildir: panelde yapılan fiyat ve stok değişiklikleri pazaryerine kendiliğinden gönderilmez. Entegrasyon ayarlarından açılabilir.'

function writeTitle(label: string, tone: 'on' | 'partial' | 'off') {
  if (tone === 'on') return 'Fiyat ve stok değişiklikleri pazaryerine otomatik gönderiliyor.'
  if (tone === 'partial') return 'Fiyat ve stok yazma akışlarından yalnız biri açık; gönderimler ikisi de açılana kadar bekletiliyor.'
  return label.includes('Ana Anahtar') ? `${writeOffHint} Bağlantının ana anahtarı kapalı.` : writeOffHint
}

const exactAge = (value: string | null | undefined) => (value && relativeAgeText(value) ? `${relativeAgeText(value)} (${formatDateTime(value)})` : 'henüz yok')

/** What one connection adds to the Entegrasyon Durumu row: the automatic write state and its Sorun cell. The cell's number is
 * the one problem count (GET /operational-issues/counts, plan 2 Dec 2026 stage 4): the connection's unseen open problems, the
 * same rows İşlem Takibi › Sorunlar lists under Açık. A connection with only problems marked "Görüldü" shows a calm
 * "N görüldü"; offers the automatic send cannot take keep their own list (and "Sorun Yok") and are named apart. */
export function statusExtras(row: PriceStockConnectionMonitor, problems: { open: number; seen: number } | null): StatusExtras {
  const state = priceStockWriteState(row)
  const open = problems?.open ?? 0
  const seen = problems?.seen ?? 0
  const lines: string[] = []
  if (open) lines.push(`${open.toLocaleString('tr-TR')} açık sorun; ayrıntı ve eylemler Sorunlar penceresinde.`)
  if (seen) lines.push(`${seen.toLocaleString('tr-TR')} sorun Görüldü olarak işaretli ve hâlâ açık; sayılmaz. Koşul düzelince kendiliğinden kapanır, yeniden olursa yeniden sayılır.`)
  if (row.invalidOffers) lines.push(`Ayrıca ${row.invalidOffers.toLocaleString('tr-TR')} gönderilemeyen teklif: kendi listesinde, Sorun Yok ile kapanır.`)
  const queue = [`Son başarılı gönderim: ${exactAge(row.lastSuccessfulPushAt)}`, `Kuyruk: ${row.queuedJobs.toLocaleString('tr-TR')}${row.waitingForOrderRead ? ` (${row.waitingForOrderRead} gönderim sipariş okumasını bekliyor)` : ''}`]
  const title = lines.join('\n')
  return {
    write: { label: state.label, tone: state.tone, title: [writeTitle(state.label, state.tone), ...queue].join('\n') },
    problem: open > 0 ? { text: open.toLocaleString('tr-TR'), tone: 'bad', title }
      : seen > 0 ? { text: `${seen.toLocaleString('tr-TR')} görüldü`, tone: 'off', title }
        : row.invalidOffers > 0 ? { text: `${row.invalidOffers.toLocaleString('tr-TR')} teklif`, tone: 'off', title } : null,
    sourceHint: `Sipariş kaynağı: ${orderSourceHint(row)}`,
    attention: open > 0
  }
}

/** The price/stock monitor read once, with each connection's extras for Entegrasyon Durumu (its Sorun cell from the one problem count). */
export function usePriceStockMonitor() {
  const monitor = useQuery({ queryKey: priceStockMonitorQueryKey, queryFn: ({ signal }) => hubPoll<ApiAnswer<'getPriceStockMonitor'>>('/price-stock-monitor', { signal }), refetchInterval: 60_000, refetchIntervalInBackground: false })
  const counts = useProblemCounts().data
  const rows = monitor.data?.connections
  const extras = useMemo(() => rows ? Object.fromEntries(rows.map(row => [row.connectionId, statusExtras(row, connectionProblems(counts, row.connectionId))])) : undefined, [rows, counts])
  return { rows, extras, anyOpen: rows?.some(row => row.priceWriteEnabled || row.stockWriteEnabled) ?? false }
}
// The emergency stop: closes every automatic write at once, after a confirmation. It never opens one.
export function EmergencyStopButton({ anyOpen, onFeedback }: { anyOpen: boolean; onFeedback: (feedback: IntegrationFeedback) => void }) {
  const client = useQueryClient()
  const [confirm, confirmDialog] = useConfirmDialog()
  const stop = useMutation({
    mutationFn: () => hubApi<ApiAnswer<'postPriceStockMonitorEmergencyStop'>>('/price-stock-monitor/emergency-stop', { method: 'POST', headers: { 'Idempotency-Key': newIdempotencyKey() }, body: '{}' }),
    onSuccess: async result => {
      onFeedback({ kind: 'success', title: 'Otomatik Yazmalar Durduruldu', message: `${result.connectionsStopped} bağlantıda otomatik fiyat-stok gönderimi kapatıldı; ${result.jobsCancelled} gönderilmemiş otomatik iş iptal edildi. Panelden başlatılan gönderimler ve sonucu beklenen istekler sürer.` })
      await Promise.all([client.invalidateQueries({ queryKey: priceStockMonitorQueryKey }), client.invalidateQueries({ queryKey: queryKeys.syncPolicies() }), client.invalidateQueries({ queryKey: queryKeys.jobs() })])
    },
    onError: reason => onFeedback(failureNotice(reason, 'Otomatik yazmalar durdurulamadı.'))
  })
  const confirmStop = async () => {
    const accepted = await confirm({ title: 'Tüm Otomatik Yazmalar Durdurulsun mu?', message: 'Her bağlantıda otomatik fiyat ve stok gönderimi kapatılır ve bekleyen fiyat-stok işleri iptal edilir. Yeniden açtığınızda kapalıyken yapılan değişiklikler gönderilmez; stok ve fiyatları elle kontrol etmeniz gerekir.', confirmLabel: 'Tümünü Durdur', destructive: true })
    if (accepted) stop.mutate()
  }
  return <>{confirmDialog}<button type="button" className="psm-stop" disabled={stop.isPending || !anyOpen} title={anyOpen ? undefined : 'Açık otomatik yazma yok.'} onClick={() => void confirmStop()}>{stop.isPending ? 'Durduruluyor…' : 'Tüm Otomatik Yazmaları Durdur'}</button></>
}
