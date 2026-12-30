// Verileri Sıfırla › Tam Sıfırlama: every record of the connection goes, issued invoices included, while its settings
// stay. The reset runs as a background job; the panel shows what it removes and, once it started, how far it is.
import type { ApiAnswer } from '../../../shared/api/api-answer'
import { useEffect, useEffectEvent, useRef, useState } from 'react'
import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query'
import { hubApi, hubPoll } from '../../../shared/api'
import { UiIcon } from '../../../shared/components'
import { newIdempotencyKey } from '../../../shared/idempotency'
import { confirmationMatches } from '../../../shared/confirmation'
import { failureNotice } from '../../../shared/notifications'
import { formatIstanbul } from '../../../shared/format-date'
import { ReauthInputs, reauthBody, reauthReady, useSecondFactorEnabled } from '../../../shared/reauth'
import { connectionFullResetItems, connectionFullResetRunning, type ConnectionFullResetJob, type ConnectionFullResetView } from '../connection-data-reset'
import type { Connection, IntegrationFeedback } from '../shared'
import '../../../shared/components/data-reset-ledger.css'
import { queryKeys } from '../../../shared/api/query-keys'
import { notPersonalField } from '../../../shared/not-personal-field'

const number = (value: number) => value.toLocaleString('tr-TR')

export function connectionFullResetQueryKey(connectionId: string) {
  return queryKeys.connectionFullReset(connectionId)
}

export function fullResetStatusText(job: ConnectionFullResetView['job']) {
  if (!job) return null
  if (connectionFullResetRunning(job.status)) return `Sıfırlama sürüyor${job.progressPercent !== null ? ` (%${job.progressPercent})` : ''}: ${job.progressLabel ?? 'Sırada bekliyor'}`
  if (job.status === 'SUCCEEDED') return `Son tam sıfırlama ${formatIstanbul(job.createdAt)} tarihinde başlatıldı ve tamamlandı.`
  if (job.status === 'CANCELLED') return 'Son tam sıfırlama iptal edildi.'
  return `Son tam sıfırlama tamamlanamadı${job.progressLabel ? `: ${job.progressLabel}` : '.'}`
}

// The notice for a watched reset that ended follows the job's final state: only SUCCEEDED is a finished reset.
export function fullResetFinishedFeedback(displayName: string, job: Pick<ConnectionFullResetJob, 'status' | 'progressLabel'>): IntegrationFeedback {
  if (job.status === 'SUCCEEDED') return { kind: 'success', title: 'Tam Sıfırlama Bitti', message: `${displayName} bağlantısının tam sıfırlaması sona erdi. Otomatik eşitleme açıksa kayıtlar yeniden çekilir.` }
  if (job.status === 'CANCELLED') return { kind: 'info', title: 'Tam Sıfırlama İptal Edildi', message: `${displayName} bağlantısının tam sıfırlaması iptal edildi; o ana kadar silinen kayıtlar geri gelmez.` }
  return { kind: 'error', title: 'Tam Sıfırlama Tamamlanamadı', message: `${displayName} bağlantısının tam sıfırlaması tamamlanamadı${job.progressLabel ? `: ${job.progressLabel}` : '.'} Ayrıntıyı İşlem Takibi’nde görebilirsiniz.` }
}

export function ConnectionFullResetPanel({ item, onFeedback, onFinished, onCancel }: { item: Connection; onFeedback: (feedback: IntegrationFeedback) => void; onFinished: (job: ConnectionFullResetJob) => void; onCancel: () => void }) {
  const client = useQueryClient()
  const [confirmation, setConfirmation] = useState('')
  // The reset takes the password again (and the authenticator code when it is on).
  const mfa = useSecondFactorEnabled()
  const [password, setPassword] = useState('')
  const [factor, setFactor] = useState('')
  const queryKey = connectionFullResetQueryKey(item.id)
  const view = useQuery({
    queryKey,
    queryFn: ({ signal }) => hubPoll<ApiAnswer<'getConnectionsByIdFullReset'>>(`/connections/${item.id}/full-reset`, { signal }),
    staleTime: 0,
    refetchInterval: query => connectionFullResetRunning(query.state.data?.job?.status) ? 3000 : false
  })
  const job = view.data?.job ?? null
  const running = connectionFullResetRunning(job?.status)
  // When the reset this panel watched ends, the lists that showed the removed records are read again.
  const watched = useRef<string | null>(null)
  const finished = useEffectEvent(onFinished)
  useEffect(() => {
    if (!job) return
    if (running) watched.current = job.jobId
    else if (watched.current === job.jobId) { watched.current = null; finished(job) }
  }, [job, running])
  const start = useMutation({
    mutationFn: () => hubApi<ApiAnswer<'postConnectionsByIdFullReset'>>(
      `/connections/${item.id}/full-reset`,
      { method: 'POST', headers: { 'Idempotency-Key': newIdempotencyKey(), 'If-Match': `"v${item.version}"` }, body: JSON.stringify({ confirmation, ...reauthBody(password, factor) }) }
    ),
    onSuccess: result => {
      client.setQueryData(queryKey, result);
      setConfirmation('');
      setPassword('');
      setFactor('');
      onFeedback({ kind: 'info', title: 'Tam Sıfırlama Başladı', message: `${item.displayName} bağlantısının verileri arka planda siliniyor; ilerlemeyi bu pencerede ve İşlem Takibi’nde izleyebilirsiniz.` })
    },
    onError: reason => onFeedback(failureNotice(reason, 'Tam sıfırlama başlatılamadı.'))
  })
  const counts = view.data ? new Map(view.data.items.map(entry => [entry.scope, entry.count])) : undefined
  // Product links name products that are already counted (removed) or kept; they are not added to the total.
  const total = counts ? connectionFullResetItems.filter(entry => entry.scope !== 'PRODUCT_LINKS').reduce((sum, entry) => sum + (counts.get(entry.scope) ?? 0), 0) : undefined
  const kept = view.data?.keptProducts ?? 0
  const confirmed = confirmationMatches(confirmation, item.displayName) && reauthReady(password, factor, mfa)
  const wordMatches = confirmationMatches(confirmation, item.displayName)
  const busy = start.isPending || running
  const status = fullResetStatusText(job)
  const notes: Array<{ warn?: boolean; text: string }> = [
    { warn: true, text: 'Bağlantının bütün verileri kalıcı olarak silinir, geri alınamaz. Eski finans ve kargo kayıtları pazaryerinin izin verdiği süreyle sınırlı olduğundan yeniden alınamayabilir.' },
    { warn: true, text: 'Kesilmiş faturalar da silinir. Faturalar E-Faturam’da ve GİB’de geçerli kalır; panelden silmek faturayı iptal etmez. Pazaryerine gönderilen fatura bağlantıları açılmaz.' },
    { warn: true, text: 'Siparişler yeniden çekilince faturasız görünür; aynı siparişe ikinci fatura kesmeyin.' },
    { text: `Pazaryerine ve E-Faturam’a yazılmaz; ${item.displayName} kayıtları sonraki eşitlemede yeniden alınabilir.` },
    { text: 'Bağlantı ayarları korunur: kimlik bilgileri, Dış Yazma ve Fatura Oluşturma seçimleri, eşitleme akışları, Stok ve Fiyat Kontrolü zamanı, stok kuralları, bildirim aboneliği. '
      + 'Eşleme şablonları ve varsayılan özellik değerleri Eşleştirmelerle birlikte silinir.' },
    ...(kept ? [{ text: `${number(kept)} ürün başka bir bağlantıda kullanıldığı ya da panelde oluşturulduğu için korunur; yalnız bu bağlantıyla bağı silinir.` }] : []),
    { text: 'Siparişlerin düşürdüğü stok geri eklenmez; yeniden çekilen siparişler stoğu ikinci kez düşürmez.' },
    { text: 'Sıfırlama arka planda çalışır ve süren eşitlemelerin bitmesini bekler.' }
  ]
  return <div className="drl connection-full-reset">
    <div className="drl-list" role="group" aria-label="Tam sıfırlamada silinecek veriler">
      <section className="drl-group">
        <header><span className="drl-gh-text"><b>Bağlantının Bütün Verileri</b><small>Ayarlar dışında bu bağlantıya ait her kayıt silinir.</small></span></header>
        <div className="drl-rows">{connectionFullResetItems.map(entry => <div key={entry.scope} className="drl-row is-on is-locked">
          <input type="checkbox" className="drl-cb" checked disabled readOnly aria-label={entry.label} />
          <span className="drl-text"><b>{entry.label}</b><small>{entry.description}</small></span>
          <span className="drl-count num">{counts?.has(entry.scope) ? `${number(counts.get(entry.scope)!)} ${entry.unit}` : view.isError ? 'Sayı alınamadı' : 'Sayılıyor…'}</span>
        </div>)}</div>
      </section>
    </div>
    <aside className="drl-receipt" aria-label="Tam sıfırlama özeti">
      <div className="drl-receipt-body">
      <h3>Tam Sıfırlama</h3>
      {status && <p className={`connection-full-reset-status${running ? ' is-running' : ''}`} role="status">{running && <i className="connection-full-reset-bar" style={{ width: `${job?.progressPercent ?? 0}%` }} />}<span>{status}</span></p>}
      <div className="drl-total"><span>Silinecek</span><span className="num">{total !== undefined ? `${number(total)} kayıt` : ''}</span></div>
      <div className="drl-notes">{notes.map((note, index) => <p key={index} className={note.warn ? 'is-warn' : undefined}><UiIcon name={note.warn ? 'alert' : 'check'} size={15} /><span>{note.text}</span></p>)}</div>
      </div>
      <div className="drl-confirm">
        <label htmlFor={`full-reset-${item.id}-confirm`}>Onaylamak için <b>{item.displayName}</b> yazın</label>
        <span className={
          `drl-field${wordMatches ? ' is-ok' : ''}`
        }>
          <input {...notPersonalField} id={`full-reset-${item.id}-confirm`} value={confirmation} onChange={event => setConfirmation(event.target.value)} disabled={busy} placeholder={item.displayName} />
          {wordMatches && <UiIcon name="check" size={16} />}
        </span>
        <ReauthInputs idPrefix={`full-reset-${item.id}`} password={password} onPassword={setPassword} factor={factor} onFactor={setFactor} mfa={mfa} disabled={busy} fieldClassName="drl-auth" inputClassName="drl-auth-in" />
        <button data-write type="button" className="destructive drl-go" onClick={() => start.mutate()} disabled={!confirmed || busy || !view.data}>{start.isPending ? 'Başlatılıyor…' : running ? 'Sıfırlama Sürüyor…' : 'Tam Sıfırla'}</button>
        <button type="button" className="secondary drl-cancel" onClick={onCancel} disabled={start.isPending}>{running ? 'Kapat' : 'Vazgeç'}</button>
      </div>
    </aside>
  </div>
}
