import { useState } from 'react'
import { useMutation, useQueryClient } from '@tanstack/react-query'
import type { ApiAnswer } from '../../../shared/api/api-answer'
import { hubApi, type Me } from '../../../shared/api'
import { queryKeys } from '../../../shared/api/query-keys'
import { RrModal } from '../../../shared/ui/rr-components'
import { notificationError } from '../../../shared/notifications'
import { canRunPttAvmRestProbe } from './pttavm-rest-probe'

type ProbeResult = ApiAnswer<'postConnectionsByIdHepsiburadaListingPageProbe'>
type ProbeAttempt = ProbeResult['attempts'][number]

// The owner's "İlan Sayfa Boyutu Denemesi" (22 Dec 2026): the first 100 Hepsiburada listings read at 10, 50 and 100 a page
// (HepsiburadaListingPageProbe). Its result sets the page size of the next listing reads; "10'luk Sayfaya Dön" undoes it.
const verdictLabels: Record<string, string> = {
  PROVEN: 'Büyük sayfa kabul edildi',
  STAYS_AT_TEN: '10\'luk sayfayla sürüyor',
  UNCLEAR: 'Deneme sonuç vermedi',
  NOT_RUN: 'Deneme yapılmadı'
}

const outcomeLabels: Record<string, string> = {
  ACCEPTED: 'Kabul edildi, aynı ilanlar geldi',
  REFUSED: 'Reddedildi',
  CAPPED: 'Daha az ilan geldi',
  DIFFERENT: 'İlanlar ya da sırası farklı',
  TOO_FEW_LISTINGS: 'Sınamaya yetecek ilan yok',
  NO_ANSWER: 'Yanıt alınamadı'
}

const count = (value: number | null | undefined) => value === null || value === undefined ? 'yok' : value.toLocaleString('tr-TR')

export function listingAttemptLine(attempt: ProbeAttempt) {
  const status = attempt.httpStatus ? `HTTP ${attempt.httpStatus}` : 'HTTP yanıtı yok'
  const answer = `yanıttaki sayfa boyutu ${count(attempt.echoedLimit)}, toplam ${count(attempt.total)}, ${count(attempt.elapsedMs)} ms`
  return `${attempt.size}'${attempt.size === 50 ? 'lik' : attempt.size === 100 ? 'lük' : 'luk'} sayfa: ${outcomeLabels[attempt.outcome] ?? attempt.outcome}, ${status}, ${count(attempt.requests)} istek, ${count(attempt.received)} ilan, ${answer}`
}

export function HepsiburadaListingProbeButton({ connectionId }: { connectionId: string }) {
  const role = useQueryClient().getQueryData<Me>(queryKeys.me())?.role
  const [result, setResult] = useState<ProbeResult | null>(null)
  const [failure, setFailure] = useState<string | null>(null)
  const [undone, setUndone] = useState(false)
  const path = `/connections/${connectionId}/hepsiburada-listing-page-probe`
  const probe = useMutation({
    mutationFn: () => hubApi<ProbeResult>(path, { method: 'POST', body: '{}' }),
    onSuccess: answer => { setFailure(null); setUndone(false); setResult(answer) },
    onError: reason => { setResult(null); setUndone(false); setFailure(notificationError(reason, 'Sayfa boyutu denemesi tamamlanamadı.').message) }
  })
  const undo = useMutation({
    mutationFn: () => hubApi<void>(path, { method: 'DELETE' }),
    onSuccess: () => { setFailure(null); setUndone(true) },
    onError: reason => setFailure(notificationError(reason, 'Sayfa boyutu 10\'a döndürülemedi.').message)
  })
  if (!canRunPttAvmRestProbe(role)) return null
  const open = result !== null || failure !== null || undone
  const close = () => { setResult(null); setFailure(null); setUndone(false) }
  const canUndo = !undone && (result === null || result.pageSize > 10)
  return <>
    <button data-write type="button" className="secondary" disabled={probe.isPending} onClick={() => probe.mutate()}
      title="İlk 100 ilanı 10'luk, 50'lik ve 100'lük sayfayla okur; Hepsiburada'ya ve kataloğa hiçbir şey yazmaz.">
      {probe.isPending ? 'Deneniyor…' : 'Sayfa Boyutunu Dene'}
    </button>
    {open && <RrModal crumb="Hepsiburada" title="İlan Sayfa Boyutu Denemesi" size="lg" onClose={close} foot={<>
      {canUndo && <button type="button" className="secondary" disabled={undo.isPending} onClick={() => undo.mutate()}>10'luk Sayfaya Dön</button>}
      <button type="button" className="secondary" onClick={close}>Kapat</button>
    </>}>
      {failure && <p role="alert">{failure}</p>}
      {undone && <p role="status">Bundan sonra başlayan ilan okumaları 10'luk sayfayla yapılır.</p>}
      {result && !undone && <div>
        <p><strong>{verdictLabels[result.verdict] ?? result.verdict}</strong></p>
        <p>{result.summary}</p>
        {result.attempts.length > 0 && <>
          <h3>Denemeler</h3>
          <ul>{result.attempts.map(attempt => <li key={attempt.size}>{listingAttemptLine(attempt)}{attempt.note ? `. ${attempt.note}` : ''}</li>)}</ul>
        </>}
        <p><small>Sonuç denetim kaydına (HEPSIBURADA_LISTING_PAGE_PROBE) yazıldı. Hepsiburada'ya, kataloğa, stok ve fiyata hiçbir şey yazılmadı.</small></p>
      </div>}
    </RrModal>}
  </>
}
