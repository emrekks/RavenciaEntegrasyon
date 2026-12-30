import { useState } from 'react'
import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query'
import { hubApi, settingsIfMatch } from '../../../shared/api'
import type { ApiAnswer } from '../../../shared/api/api-answer'
import { queryKeys } from '../../../shared/api/query-keys'
import { Busy, ErrorBox, TitleHint } from '../../../shared/components'
import { newIdempotencyKey } from '../../../shared/idempotency'
import { failureNotice } from '../../../shared/notifications'
import { PanelSelect } from '../../../shared/PanelSelect'
import { parseTrEntry, parseTrPercent, trNumberInput } from '../../../shared/tr-number'
import { useLacksElevatedRole } from '../../elevated-role'
import type { IntegrationFeedback } from '../shared'
import type { CostFigureFacts } from './connection-screen-facts'
import { IntegrationFeedbackToast } from './IntegrationFeedbackToast'

type CostFigures = ApiAnswer<'getConnectionsByIdCostFigures'>

const twoDigits = new Intl.NumberFormat('tr-TR', { minimumFractionDigits: 2, maximumFractionDigits: 2 })

// The shop's own commission, cargo and service fee on one marketplace. An empty box leaves the panel's estimate, which the box shows
// in grey; what the marketplace really charged wins over both.
export function StoreCostFiguresPanel({ connectionId, facts }: { connectionId: string; facts: CostFigureFacts }) {
  const figures = useQuery({ queryKey: queryKeys.costFigures(connectionId), queryFn: ({ signal }) => hubApi<CostFigures>(`/connections/${connectionId}/cost-figures`, { signal }) })
  // Kept here: a save draws the form anew with the saved figures.
  const [feedback, setFeedback] = useState<IntegrationFeedback | null>(null)
  if (figures.isLoading) return <Busy text="Masraf sayıları yükleniyor…" />
  if (figures.isError || !figures.data) return <ErrorBox error={figures.error} onRetry={() => void figures.refetch()} />
  return <>
    <CostFiguresForm key={figures.data.version} connectionId={connectionId} facts={facts} figures={figures.data} onFeedback={setFeedback} />
    <IntegrationFeedbackToast feedback={feedback} connectionId={connectionId} onClose={() => setFeedback(null)} />
  </>
}

function CostFiguresForm({ connectionId, facts, figures, onFeedback }: { connectionId: string; facts: CostFigureFacts; figures: CostFigures; onFeedback: (feedback: IntegrationFeedback) => void }) {
  const client = useQueryClient()
  const lacksRole = useLacksElevatedRole()
  const feeIsShare = facts.serviceFee === 'share'
  const savedFee = feeIsShare ? figures.serviceFeeRate : figures.serviceFee
  const [typed, setTyped] = useState(() => ({ commission: trNumberInput(figures.commissionRate), cargo: trNumberInput(figures.cargo), fee: trNumberInput(savedFee) }))
  const [shopPaysReturn, setShopPaysReturn] = useState(figures.paysReturnCargo ?? true)
  const { panel } = figures
  const panelFee = feeIsShare ? panel.serviceFeeRate : panel.serviceFee
  const fields = [
    {
      key: 'commission', label: 'Komisyon (%)', parse: parseTrPercent, empty: facts.commissionOnOrder ? 'Siparişteki oran' : 'Mağazanın ortalaması',
      hint: facts.commissionOnOrder ? 'Siparişte oran yazıyorsa o kullanılır. Bu sayı, oranı yazmayan siparişte ve Fiyat Hesapla’da geçerlidir.' : 'Pazaryeri oranı siparişte bildirmez; kesinti kaydı gelene kadar bu oran kullanılır.'
    },
    {
      key: 'cargo', label: 'Sipariş Başına Kargo (₺)', parse: parseTrEntry, empty: panel.cargo != null ? twoDigits.format(panel.cargo) : facts.cargoFromInvoices ? 'Son 60 günde fatura yok' : 'Desiye göre tarife',
      hint: panel.cargoLearned ? 'KDV dahil. Gri yazan tutar, mağazanızın kargo faturalarında en çok görülen tutardır.' : 'KDV dahil. Kendi kargo anlaşmanız varsa sipariş başına ödediğiniz tutarı yazın.'
    },
    {
      key: 'fee', label: feeIsShare ? 'Hizmet Bedeli (%)' : 'Hizmet Bedeli (₺)', parse: feeIsShare ? parseTrPercent : parseTrEntry, empty: panelFee == null ? 'Panelin tahmini' : twoDigits.format(panelFee),
      hint: feeIsShare ? 'KDV dahil, satışın yüzdesi.' : 'KDV dahil, sipariş başına.'
    }
  ] as const
  // null: the box is empty, so the panel's estimate stays; undefined: it cannot be read.
  const read = (key: keyof typeof typed, parse: (raw: string) => number | null) => typed[key].trim() === '' ? null : parse(typed[key]) ?? undefined
  const [commissionRate, cargo, fee] = fields.map(field => read(field.key, field.parse))
  const complete = commissionRate !== undefined && cargo !== undefined && fee !== undefined
  const own = Object.values(typed).some(value => value.trim() !== '') || !shopPaysReturn
  const save = useMutation({
    mutationFn: () => hubApi<CostFigures>(`/connections/${connectionId}/cost-figures`, {
      method: 'PUT', headers: { ...settingsIfMatch(figures.version), 'Idempotency-Key': newIdempotencyKey() },
      body: JSON.stringify({ commissionRate, cargo, serviceFee: feeIsShare ? null : fee, serviceFeeRate: feeIsShare ? fee : null, paysReturnCargo: shopPaysReturn ? null : false })
    }),
    onSuccess: result => {
      onFeedback({ kind: 'success', title: 'Masraf Sayıları Kaydedildi', message: 'Raporlar, gerçek kesintisi gelmemiş siparişleri bundan sonra bu sayılarla hesaplar.' })
      client.setQueryData(queryKeys.costFigures(connectionId), result)
      for (const report of [queryKeys.costFiguresList(), queryKeys.reportsSales(), queryKeys.reportOrderProfit(), queryKeys.reportsProfitRate(), queryKeys.reportsPayouts(), queryKeys.reportsPayoutLines(),
        queryKeys.commissionTariffRows(), queryKeys.promotionOffer(), queryKeys.dashboard()]) void client.invalidateQueries({ queryKey: report })
    },
    onError: reason => onFeedback(failureNotice(reason, 'Masraf sayıları kaydedilemedi.'))
  })
  return <section className="cs-form-card">
    <div className="cs-form-head"><h3>Masraf Sayıları<TitleHint label="Masraf Sayıları">Raporlar, Hakediş ve Fiyat Hesapla bu mağazada bu sayıları kullanır. Yalnız kendi mağazanızı etkiler.</TitleHint></h3></div>
    <form onSubmit={event => { event.preventDefault(); if (complete && !lacksRole) save.mutate() }}>
      <div className="cs-form-grid">
        {fields.map(field => <label key={field.key}><span>{field.label}<TitleHint label={field.label}>{field.hint}</TitleHint></span><input type="text" inputMode="decimal" autoComplete="off"
          aria-label={field.label} value={typed[field.key]} placeholder={field.empty} readOnly={lacksRole}
          aria-invalid={read(field.key, field.parse) === undefined} onChange={event => setTyped({ ...typed, [field.key]: event.target.value })} /></label>)}
        <label>İade Kargosunu Ödeyen<PanelSelect ariaLabel="İade Kargosunu Ödeyen" value={shopPaysReturn ? 'shop' : 'other'} disabled={lacksRole} onChange={value => setShopPaysReturn(value === 'shop')}
          options={[{ value: 'shop', label: 'Mağaza' }, { value: 'other', label: 'Müşteri ya da Pazaryeri' }]} /></label>
      </div>
      <p className="connection-settings-field-help">{complete
        ? 'Boş kutuda gri yazan tahmin kullanılır; özel anlaşmanız varsa kendi sayınızı yazın. Pazaryerinin kestiği gerçek tutar gelince o geçerli olur.'
        : 'Kızaran kutudaki sayı okunamadı; 12,5 biçiminde yazın ya da kutuyu boş bırakın.'}</p>
      <div className="cs-form-foot">
        {own && !lacksRole && <button type="button" className="secondary" onClick={() => { setTyped({ commission: '', cargo: '', fee: '' }); setShopPaysReturn(true) }}>Tahminlere Dön</button>}
        <button disabled={!complete || lacksRole || save.isPending} title={lacksRole ? 'Yalnız sahip ve yönetici değiştirebilir.' : undefined}>{save.isPending ? 'Kaydediliyor…' : 'Masrafları Kaydet'}</button>
      </div>
    </form>
  </section>
}
