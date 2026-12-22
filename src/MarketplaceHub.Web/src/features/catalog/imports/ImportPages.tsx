// İçe aktarımlar (/imports, /imports/:id).
import type { ApiAnswer } from '../../../shared/api/api-answer'
import { useState, type FormEvent } from 'react'
import { Link, useParams } from 'react-router'
import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query'
import { hubApi, hubPoll, loadAllPages } from '../../../shared/api'
import { newIdempotencyKey, sendWithVersionedIdempotencyKey, versionedIdempotencyKey } from '../../../shared/idempotency'
import { CardBackgroundIcon, type CardIconName, type CardTone } from '../../../shared/components/CardBackgroundIcon'
import { EmptyState } from '../../../shared/components/EmptyState'
import { ErrorToast, MessageToast } from '../../../shared/components/NoticeToast'
import { saveFailedMessage, saveText } from '../../../shared/save-file'
import { statusLabel } from '../../../shared/status-labels'
import { Page, Tag, Versioned } from '../shared'
import { importSessionPollInterval } from './import-status'
import { importTemplateCsv, importTemplateFields, importTemplateHeaders } from './import-template'
import { queryKeys } from '../../../shared/api/query-keys'

type ImportSession = Versioned & { sourceType: string; status: string; totalRows: number; validRows: number; errorRows: number; reviewRows: number; sourceAssetId: string | null }
type Candidate = Versioned & { matchRule: string; safeSummary: string; productId: string | null; variantId: string | null }

// Preview rows carry warnings (an unknown or ambiguous category, a switched-off brand) in the summary.
function candidateWarnings(safeSummary: string): string[] {
  try {
    const parsed: unknown = JSON.parse(safeSummary)
    if (!parsed || typeof parsed !== 'object' || !('warnings' in parsed) || !Array.isArray(parsed.warnings)) return []
    return parsed.warnings.filter((item): item is string => typeof item === 'string')
  } catch {
    return []
  }
}

// "Şablon İndir" was a link: the page's button rules would shrink its text and padding (measured at 390, 900 and 1440 px).
const templateButtonLook = { minHeight: 36, padding: '0 16px', fontSize: 'inherit', fontWeight: 600, lineHeight: 'inherit' }

function useImportTask() {
  const [error, setError] = useState<unknown>()
  const pending = useMutation({ mutationFn: (task: () => Promise<unknown>) => task(), onMutate: () => setError(undefined), onError: reason => setError(reason) })
  return { error, pending }
}

export function ImportsPage() {
  const client = useQueryClient()
  const { error, pending } = useImportTask()
  const query = useQuery({ queryKey: queryKeys.imports(), queryFn: ({ signal }) => loadAllPages<ImportSession>('/imports', { signal }) })
  function create(sourceType: string) {
    if (pending.isPending) return
    pending.mutate(async () => {
      await hubApi('/imports', { method: 'POST', headers: { 'Idempotency-Key': newIdempotencyKey() }, body: JSON.stringify({ sourceType, connectionId: null }) })
      await client.invalidateQueries({ queryKey: queryKeys.imports() })
    })
  }
  return <Page title="İçe Aktarımlar"
    eyebrow="Katalog"
    className="catalog-list-page"
    action={
    <div className="actions"><button type="button" disabled={pending.isPending} onClick={() => create('CSV')}>CSV Başlat</button><button type="button" disabled={pending.isPending} onClick={() => create('XLSX')}>XLSX Başlat</button></div>
  }>
    <ErrorToast title="İçe Aktarım Hatası" error={error ?? query.error} />
    {
      !query.data?.items.length ? <EmptyState title="Henüz İçe Aktarım Yok">İçe aktarma başlattığınızda oturumlar burada listelenir.</EmptyState> : <div className="table-wrap">
        <table>
          <thead><tr><th scope="col">Kaynak</th><th scope="col">Durum</th><th scope="col">Satır</th><th scope="col"></th></tr></thead>
          <tbody>{query.data.items.map(item => <tr key={item.id}><td>{item.sourceType}</td><td><Tag>{statusLabel(item.status)}</Tag></td><td>{item.validRows}/{item.totalRows}</td><td><Link to={`/imports/${item.id}`}>İncele</Link></td></tr>)}</tbody>
        </table>
      </div>
    }
  </Page>
}

export function ImportDetailPage() {
  const { id } = useParams()
  const client = useQueryClient()
  const { error, pending } = useImportTask()
  const [templateFailed, setTemplateFailed] = useState(false)
  // Re-read only while the worker moves the import on; a finished import is not polled.
  const session = useQuery({
    queryKey: queryKeys.import(id),
    queryFn: ({ signal }) => hubPoll<ApiAnswer<'getImportsById'>>(`/imports/${id}`, { signal }),
    enabled: !!id,
    refetchInterval: query => importSessionPollInterval(query.state.data?.status)
  })
  const candidates = useQuery({ queryKey: queryKeys.candidates(id), queryFn: ({ signal }) => loadAllPages<Candidate>(`/imports/${id}/candidates`, { signal }), enabled: session.data?.status === 'REVIEW_REQUIRED' })
  function upload(event: FormEvent<HTMLFormElement>) {
    event.preventDefault()
    if (pending.isPending) return
    const form = event.currentTarget
    pending.mutate(async () => {
      await hubApi(`/imports/${id}/source-file`, { method: 'POST', headers: { 'Idempotency-Key': newIdempotencyKey() }, body: new FormData(form) })
      await client.invalidateQueries({ queryKey: queryKeys.import(id) })
    })
  }
  function map(event: FormEvent<HTMLFormElement>) {
    event.preventDefault()
    if (pending.isPending || !session.data) return
    const version = session.data.version
    const data = new FormData(event.currentTarget)
    const headers = String(data.get('headers')).split(',').map(x => x.trim())
    const fields = String(data.get('fields')).split(',').map(x => x.trim())
    pending.mutate(async () => {
      await hubApi(
        `/imports/${id}/column-mapping`,
        {
          method: 'PUT',
          headers: { 'If-Match': `"v${version}"` },
          body: JSON.stringify({ profileName: 'Manuel eşleme', variantGroupKey: null, mappings: headers.map((sourceColumn, sortOrder) => ({ sourceColumn, targetField: fields[sortOrder], sortOrder })) })
        }
      )
      await client.invalidateQueries({ queryKey: queryKeys.import(id) })
    })
  }
  function saveTemplate() {
    setTemplateFailed(false)
    saveText(importTemplateCsv(), 'urun-iceri-aktarma-sablonu.csv', 'text/csv;charset=utf-8').catch(() => setTemplateFailed(true))
  }
  function job(kind: 'preview' | 'apply') {
    if (pending.isPending) return
    // The same key for a double click or a resend after a lost answer; a fresh one after any HTTP error (G4).
    const versionedKey = versionedIdempotencyKey(`import-${kind}`, id ?? '', session.data?.version ?? 0)
    pending.mutate(async () => {
      await sendWithVersionedIdempotencyKey(versionedKey, key => hubApi(`/imports/${id}/${kind}-jobs`, { method: 'POST', headers: { 'Idempotency-Key': key } }))
      await client.invalidateQueries({ queryKey: queryKeys.import(id) })
    })
  }
  function decide(candidate: Candidate, decision: 'CREATE' | 'LINK' | 'SKIP') {
    if (pending.isPending) return
    pending.mutate(async () => {
      await hubApi(
        `/imports/${id}/decisions/${candidate.id}`,
        { method: 'PUT', headers: { 'If-Match': `"v${candidate.version}"` }, body: JSON.stringify({ decision, productId: decision === 'LINK' ? candidate.productId : null, variantId: decision === 'LINK' ? candidate.variantId : null }) }
      )
      await client.invalidateQueries({ queryKey: queryKeys.candidates(id) })
      await client.invalidateQueries({ queryKey: queryKeys.import(id) })
    })
  }
  if (!session.data) return <Page title="İçe Aktarım" eyebrow="Katalog" className="catalog-list-page"><ErrorToast title="İçe Aktarım Yüklenemedi" error={session.error} /><p>Yükleniyor…</p></Page>
  const metrics: Array<[
    string,
    string | number,
    CardIconName,
    CardTone?
  ]> = [
    ['Durum', statusLabel(session.data.status), 'activity'],
    ['Toplam', session.data.totalRows, 'layers'],
    ['Geçerli', session.data.validRows, 'circleCheck', 'ok'],
    ['Hatalı', session.data.errorRows, 'alert', session.data.errorRows > 0 ? 'bad' : undefined]
  ]
  return <Page title={`İçe Aktarım ${session.data.id.slice(0, 8)}`} eyebrow="Katalog" className="catalog-list-page">
    <div className="metrics">{metrics.map(([label, value, icon, tone]) => <article key={label}><CardBackgroundIcon name={icon} tone={tone} /><small>{label}</small><strong>{value}</strong></article>)}</div>
    <ErrorToast title="İçe Aktarım İşlemi Başarısız" error={error} />
    {templateFailed && <MessageToast kind="error" message={saveFailedMessage} onClose={() => setTemplateFailed(false)} />}
    {session.data.status === 'CREATED' && <div className="detail-grid">
      <form className="panel" onSubmit={upload}><h2>1. Dosya</h2><input name="file" type="file" accept=".csv,.xlsx" required /><button disabled={pending.isPending}>Yükle</button></form>
      <form className="panel"
        onSubmit={
        map
      }>
        <h2>2. Kolon Eşleme</h2>
        <label>Başlıklar<input name="headers" defaultValue={importTemplateHeaders} placeholder="Ürün,SKU,Barkod" required /></label>
        <label>Hedefler<input name="fields" defaultValue={importTemplateFields} placeholder="title,sku,barcode" required /></label>
        <p className="rv-field-hint">Şablonun sütunları hazır eşlenmiştir. Garanti Süresi (Ay): 0-240 (0 = garanti yok), Teslimat Süresi (Gün): 1-30; boş bırakılırsa garanti yok ve 1 gün kalır.</p>
        <div className="actions">
          <button disabled={pending.isPending}>Kaydet</button>
          <button type="button" className="secondary" style={templateButtonLook} onClick={saveTemplate}>Şablon İndir</button>
        </div>
      </form>
    </div>}
    <div className="actions spaced">
      {session.data.status === 'CREATED' && session.data.sourceAssetId && <button type="button" disabled={pending.isPending} onClick={() => job('preview')}>Önizleme Oluştur</button>}
      {session.data.status === 'READY_TO_APPLY' && <button type="button" disabled={pending.isPending} onClick={() => job('apply')}>Kararları Uygula</button>}
      {session.data.errorRows > 0 && <a className="button-link secondary" href={`/api/v1/imports/${id}/errors.csv`}>Hataları İndir</a>}
    </div>
    {
      candidates.data?.items.map(candidate => <article className="candidate"
        key={
        candidate.id
      }>
        <div><Tag>{candidate.matchRule}</Tag><code>{candidate.safeSummary}</code>{candidateWarnings(candidate.safeSummary).map(warning => <p className="rv-field-hint" role="note" key={warning}>{warning}</p>)}</div>
        <div className="actions">
          <button type="button" disabled={pending.isPending} onClick={() => decide(candidate, 'CREATE')}>Yeni</button>
          {candidate.productId && <button type="button" disabled={pending.isPending} onClick={() => decide(candidate, 'LINK')}>Eşle</button>}
          <button type="button" className="secondary" disabled={pending.isPending} onClick={() => decide(candidate, 'SKIP')}>Atla</button>
        </div>
      </article>)
    }
  </Page>
}
