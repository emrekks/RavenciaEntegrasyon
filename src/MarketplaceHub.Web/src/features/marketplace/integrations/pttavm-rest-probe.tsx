import { useState } from 'react'
import { useMutation, useQueryClient } from '@tanstack/react-query'
import type { ApiAnswer } from '../../../shared/api/api-answer'
import { hubApi, type Me } from '../../../shared/api'
import { queryKeys } from '../../../shared/api/query-keys'
import { RrModal } from '../../../shared/ui/rr-components'
import { notificationError } from '../../../shared/notifications'

type ProbeResult = ApiAnswer<'postConnectionsByIdPttavmRestProbe'>
type ProbeAttempt = ProbeResult['attempts'][number]
type ProbeSample = ProbeResult['samples'][number]

// The owner's "PttAVM REST okuma denemesi" (6 Dec 2026): up to three read-only get-by-barcodes calls with the stored API user
// (PttAvmRestReadProbe). Nothing is written; the answer says whether an hourly per-variant stock check could use REST.
export const outcomeLabels: Record<string, string> = {
  OK_WITH_VARIANTS: 'Varyant stoğu geldi',
  OK_WITHOUT_VARIANTS: 'Yanıt var, varyant stoğu yok',
  NOT_FOUND: 'Kimlik geçti, barkod bulunamadı',
  AUTH_REFUSED: 'Kimlik reddedildi',
  TIMEOUT: 'Zaman aşımı',
  OTHER: 'Beklenmeyen yanıt',
  NOT_RUN: 'Deneme yapılmadı'
}

export const outcomeLabel = (outcome: string) => outcomeLabels[outcome] ?? outcome

const amount = (value: number | null | undefined) => value === null || value === undefined ? '—' : value.toLocaleString('tr-TR')

export function attemptLine(attempt: ProbeAttempt) {
  const status = attempt.httpStatus ? `HTTP ${attempt.httpStatus}` : 'HTTP yanıtı yok'
  return `${attempt.label}, ${attempt.description}, ${attempt.host}${attempt.path}, ${status}, ${outcomeLabel(attempt.outcome)}, ${attempt.responseBytes.toLocaleString('tr-TR')} bayt`
}

export function sampleLine(sample: ProbeSample) {
  const kind = sample.kind === 'MODEL' ? 'Model' : 'Varyant'
  if (!sample.found) return `${kind} ${sample.barcode}: yanıtta yok`
  const variant = sample.kind === 'VARIANT' ? `, varyant stoğu ${amount(sample.variantQuantity)}, varyant fiyatı ${amount(sample.variantPrice)}` : ''
  return `${kind} ${sample.barcode}: stok ${amount(sample.quantity)}, KDV'li fiyat ${amount(sample.priceWithVat)}, kodu ve stoğu olan varyant ${sample.variantsWithCodeAndStock}/${sample.variantCount}${variant}`
}

export function canRunPttAvmRestProbe(role: string | null | undefined) {
  return ['OWNER', 'ADMINISTRATOR'].includes((role ?? '').toUpperCase())
}

export function PttAvmRestProbeButton({ connectionId }: { connectionId: string }) {
  const role = useQueryClient().getQueryData<Me>(queryKeys.me())?.role
  const [result, setResult] = useState<ProbeResult | null>(null)
  const [failure, setFailure] = useState<string | null>(null)
  const probe = useMutation({
    mutationFn: () => hubApi<ProbeResult>(`/connections/${connectionId}/pttavm-rest-probe`, { method: 'POST', body: '{}' }),
    onSuccess: answer => { setFailure(null); setResult(answer) },
    onError: reason => { setResult(null); setFailure(notificationError(reason, 'REST okuma denemesi tamamlanamadı.').message) }
  })
  if (!canRunPttAvmRestProbe(role)) return null
  const open = result !== null || failure !== null
  const close = () => { setResult(null); setFailure(null) }
  return <>
    <button data-write type="button"
      className="secondary"
      disabled={
      probe.isPending
    }
      onClick={
      () => probe.mutate()
    }
      title="PttAVM REST ürün okumasını kayıtlı API kullanıcısıyla dener; hiçbir şey yazmaz.">
      {probe.isPending ? 'Deneniyor…' : 'REST Okumasını Dene'}
    </button>
    {open && <RrModal crumb="PttAVM" title="REST Okuma Denemesi" size="lg" onClose={close} foot={<button type="button" className="secondary" onClick={close}>Kapat</button>}>
      {failure ? <p role="alert">{failure}</p> : result && <div>
        <p><strong>{outcomeLabel(result.verdict)}</strong></p>
        <p>{result.summary}</p>
        {result.modelBarcode && <p>Örnek barkodlar: model {result.modelBarcode}, varyant {result.variantBarcode}</p>}
        {
          result.attempts.length > 0 && <>
            <h3>Denemeler</h3>
            <ul>{result.attempts.map(attempt => <li key={attempt.label}>{attemptLine(attempt)}{attempt.note ? `, ${attempt.note}` : ''}{attempt.fields.length > 0 ? <><br /><small>Alanlar: {attempt.fields.join(', ')}</small></> : null}</li>)}</ul>
          </>
        }
        {result.samples.length > 0 && <><h3>Örnek Barkodlar</h3><ul>{result.samples.map(sample => <li key={sample.kind}>{sampleLine(sample)}</li>)}</ul></>}
        <p><small>Sonuç denetim kaydına (PTTAVM_REST_PROBE) yazıldı. Pazaryerine ve kataloğa hiçbir şey yazılmadı; bağlantı durumu değişmedi.</small></p>
      </div>}
    </RrModal>}
  </>
}
