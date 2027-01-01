import { useState } from 'react'
import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query'
import { hubApi, settingsIfMatch } from '../../../shared/api'
import type { ApiAnswer } from '../../../shared/api/api-answer'
import { queryKeys } from '../../../shared/api/query-keys'
import { Busy, ErrorBox, TitleHint } from '../../../shared/components'
import { formatMoney } from '../../../shared/format-money'
import { newIdempotencyKey } from '../../../shared/idempotency'
import { failureNotice } from '../../../shared/notifications'
import { PanelSelect } from '../../../shared/PanelSelect'
import { parseTrEntry, parseTrPercent, trNumberInput } from '../../../shared/tr-number'
import { useLacksElevatedRole } from '../../elevated-role'
import type { IntegrationFeedback } from '../shared'
import { IntegrationFeedbackToast } from './IntegrationFeedbackToast'

type OrderCosts = ApiAnswer<'getConnectionsByIdOrderCosts'>

// The example order the form works its figures out on.
const EXAMPLE = 1000
const fields = [
  { key: 'cargo', label: 'Sipariş Başına Kargo (₺)', parse: parseTrEntry },
  { key: 'cardPercent', label: 'Kart Kesintisi (%)', parse: parseTrPercent },
  { key: 'cardFixed', label: 'Kart İşlem Ücreti (₺)', parse: parseTrEntry },
  { key: 'platformPercent', label: 'Shopify Kesintisi (%)', parse: parseTrPercent }
] as const

// What an order of the shop's own store costs it: the reports take its cargo and payment fees from here.
export function OrderCostsPanel({ connectionId }: { connectionId: string }) {
  const costs = useQuery({ queryKey: queryKeys.orderCosts(connectionId), queryFn: ({ signal }) => hubApi<OrderCosts>(`/connections/${connectionId}/order-costs`, { signal }) })
  // Kept here: a save draws the form anew with the saved figures.
  const [feedback, setFeedback] = useState<IntegrationFeedback | null>(null)
  if (costs.isLoading) return <Busy text="Sipariş masrafları yükleniyor…" />
  if (costs.isError || !costs.data) return <ErrorBox error={costs.error} onRetry={() => void costs.refetch()} />
  // Drawn anew only when the figures changed: a connection test moves the version alone and must not take what is being typed.
  const { cargo, cardPercent, cardFixed, platformPercent, paysReturnCargo } = costs.data
  return <>
    <OrderCostsForm key={[cargo, cardPercent, cardFixed, platformPercent, paysReturnCargo].join('|')} connectionId={connectionId} costs={costs.data} onFeedback={setFeedback} />
    <IntegrationFeedbackToast feedback={feedback} connectionId={connectionId} onClose={() => setFeedback(null)} />
  </>
}

function OrderCostsForm({ connectionId, costs, onFeedback }: { connectionId: string; costs: OrderCosts; onFeedback: (feedback: IntegrationFeedback) => void }) {
  const client = useQueryClient()
  const lacksRole = useLacksElevatedRole()
  const [typed, setTyped] = useState(() => ({ cargo: trNumberInput(costs.cargo), cardPercent: trNumberInput(costs.cardPercent), cardFixed: trNumberInput(costs.cardFixed), platformPercent: trNumberInput(costs.platformPercent) }))
  const [paysReturnCargo, setPaysReturnCargo] = useState(costs.paysReturnCargo ?? false)
  const cargo = parseTrEntry(typed.cargo)
  const cardPercent = parseTrPercent(typed.cardPercent)
  const cardFixed = parseTrEntry(typed.cardFixed)
  const platformPercent = parseTrPercent(typed.platformPercent)
  const ratesTakeAll = cardPercent !== null && platformPercent !== null && cardPercent + platformPercent >= 100
  const complete = cargo !== null && cardPercent !== null && cardFixed !== null && platformPercent !== null && !ratesTakeAll
  const fee = complete ? EXAMPLE * (cardPercent + platformPercent) / 100 + cardFixed : 0
  const save = useMutation({
    mutationFn: () => hubApi<OrderCosts>(`/connections/${connectionId}/order-costs`, {
      method: 'PUT', headers: { ...settingsIfMatch(costs.version), 'Idempotency-Key': newIdempotencyKey() }, body: JSON.stringify({ cargo, cardPercent, cardFixed, platformPercent, paysReturnCargo })
    }),
    onSuccess: result => {
      onFeedback({ kind: 'success', title: 'Sipariş Masrafları Kaydedildi', message: 'Raporlar bütün dönemleri bundan sonra bu tutarlarla hesaplar.' })
      client.setQueryData(queryKeys.orderCosts(connectionId), result)
      void client.invalidateQueries({ queryKey: queryKeys.connection(connectionId) })
      for (const report of [queryKeys.reportsSales(), queryKeys.reportOrderProfit(), queryKeys.reportsProfitRate()]) void client.invalidateQueries({ queryKey: report })
    },
    onError: reason => onFeedback(failureNotice(reason, 'Sipariş masrafları kaydedilemedi.'))
  })
  return <section className="cs-form-card">
    <div className="cs-form-head"><h3>Sipariş Masrafları<TitleHint label="Sipariş Masrafları">Shopify siparişinin kargosunu ve kart kesintisini hiçbir pazaryeri bildirmez; raporlar kârı buradaki tutarlarla hesaplar.</TitleHint></h3></div>
    <form onSubmit={event => { event.preventDefault(); if (complete && !lacksRole) save.mutate() }}>
      <div className="cs-form-grid">
        {fields.map(field => <label key={field.key}>{field.label}<input type="text" inputMode="decimal" autoComplete="off" value={typed[field.key]} readOnly={lacksRole}
          aria-invalid={typed[field.key].trim() !== '' && field.parse(typed[field.key]) === null} onChange={event => setTyped({ ...typed, [field.key]: event.target.value })} /></label>)}
        <label>İade Kargosunu Ödeyen<PanelSelect ariaLabel="İade Kargosunu Ödeyen" value={paysReturnCargo ? 'shop' : 'customer'} disabled={lacksRole} onChange={value => setPaysReturnCargo(value === 'shop')}
          options={[{ value: 'customer', label: 'Müşteri' }, { value: 'shop', label: 'Mağaza' }]} /></label>
      </div>
      <p className="connection-settings-field-help">{complete
        ? `Örnek: ${formatMoney(EXAMPLE)} tutarında kartlı siparişten ${formatMoney(cargo)} kargo ve ${formatMoney(fee)} kesinti düşülür. Havale ve kapıda ödemede yalnız kargo düşülür.`
        : ratesTakeAll ? 'Kart ve Shopify kesintisinin toplamı %100’den küçük olmalı.' : 'Dört alanı da doldurun; ödemediğiniz kalem için 0 yazın. Boş kaldıkça Shopify siparişlerinin kârı hesaplanmaz.'}</p>
      <div className="cs-form-foot">
        <button data-write="setting" disabled={!complete || lacksRole || save.isPending} title={lacksRole ? 'Yalnız sahip ve yönetici değiştirebilir.' : undefined}>{save.isPending ? 'Kaydediliyor…' : 'Masrafları Kaydet'}</button></div>
    </form>
  </section>
}
