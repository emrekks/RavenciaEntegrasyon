import { useEffect, useState, type ReactNode } from 'react'
import { Link } from 'react-router'
import { Pager } from '../../shared/components/Pager'
import { copyText } from '../../shared/copy-text'
import { formatMoney } from '../../shared/format-money'
import { RrError, RrLoading } from '../../shared/ui/rr-components'
import { hasInvoiceFailureReason, invoiceFailureReason } from '../invoicing/invoice-failure-reasons'

// The pieces the API Sağlık detail windows share (MonitorDetailDialogs and the problem tabs it loads on demand).
export const PAGE_SIZE = 50

export function qs(values: Record<string, string | number>) {
  return Object.entries(values).filter(([, value]) => value !== '').map(([key, value]) => `${key}=${encodeURIComponent(String(value))}`).join('&')
}

export function useDebounced(value: string, delay = 300) {
  const [debounced, setDebounced] = useState(value)
  useEffect(() => { const timer = window.setTimeout(() => setDebounced(value), delay); return () => window.clearTimeout(timer) }, [value, delay])
  return debounced
}

export const money = (value: number | null | undefined, currency?: string | null) => value == null ? '—' : formatMoney(value, currency ?? 'TRY')

export function CopyCode({ value, label }: { value: string | null | undefined; label: string }) {
  const [copied, setCopied] = useState(false)
  if (!value) return <span className="md-code md-none">—</span>
  return <button type="button"
    className="md-code"
    title={
    `${label} kopyala: ${value}`
  }
    onClick={
    () => { void copyText(value).then(done => { if (done) { setCopied(true); window.setTimeout(() => setCopied(false), 1200) } }) }
  }>
    {copied ? 'Kopyalandı' : value}
  </button>
}

// A failed attempt's error: a known code reads as its existing Turkish sentence, otherwise the stored sentence stays
// as it came; the raw code is the small second line. An unknown code stays as it is.
export function ErrorCell({ code, summary }: { code?: string | null; summary?: string | null }) {
  const text = hasInvoiceFailureReason(code) ? invoiceFailureReason(code!) : summary ?? null
  return <span className="md-err"><span>{text ?? '—'}</span>{code && <small className="md-errcode">{code}</small>}</span>
}

export function Identity({ barcode, sku }: { barcode?: string | null; sku?: string | null }) {
  return <span className="md-ident"><CopyCode value={barcode} label="Barkod" />{sku && sku !== barcode ? <CopyCode value={sku} label="Stok kodu" /> : null}</span>
}

export function Product({ title, variant }: { title?: string | null; variant?: string | null }) {
  return <span className="md-prod"><b title={title ?? undefined}>{title || 'Ürün adı yok'}</b>{variant ? <small>{variant}</small> : null}</span>
}

// The product opens in a new tab (this window and the list stay where they are); a job opens its detail over the page.
export const openProduct = (productId?: string | null) => productId ? <Link className="rr-btn rr-link" to={`/products/${productId}`} target="_blank" rel="noopener noreferrer">Ürünü Aç</Link> : <span className="md-none">—</span>
export function OpenJob({ jobId, onOpenJob }: { jobId: string; onOpenJob?: (jobId: string) => void }) {
  return onOpenJob ? <button type="button" className="rr-btn rr-link" onClick={() => onOpenJob(jobId)}>İşi Aç</button> : <Link className="rr-btn rr-link" to={`/jobs?ara=${encodeURIComponent(jobId)}`}>İşi Aç</Link>
}

// The list shrank under the person (a fix elsewhere, a refresh): a page past the last one is an empty page with no pager, so it goes back to the last real page.
export function useClampPage(data: { items: unknown[]; pageSize: number } | undefined, total: number | undefined, page: number, setPage: (page: number) => void) {
  useEffect(() => { if (data && total != null && data.items.length === 0 && total > 0 && page > 1) setPage(Math.max(1, Math.ceil(total / data.pageSize))) }, [data, total, page, setPage])
}

export function PagedFoot({ page, pageSize, total, onPage, shown }: { page: number; pageSize: number; total: number; onPage: (page: number) => void; shown: number }) {
  const pages = Math.max(1, Math.ceil(total / pageSize))
  return <div className="md-foot">
    <span className="rr-lead">{total.toLocaleString('tr-TR')} kayıttan {shown ? `${((page - 1) * pageSize + 1).toLocaleString('tr-TR')}–${((page - 1) * pageSize + shown).toLocaleString('tr-TR')}` : '0'} gösteriliyor</span>
    {pages > 1 ? <Pager page={page} totalPages={pages} onPageChange={onPage} /> : null}
  </div>
}

export function Body({ query, empty, children }: { query: { isPending: boolean; isError: boolean; error: unknown; refetch: () => unknown }; empty: boolean; children: ReactNode }) {
  if (query.isPending) return <RrLoading />
  if (query.isError) return <RrError error={query.error} onRetry={() => void query.refetch()} />
  if (empty) return <p className="rr-lead md-empty">Bu listede kayıt yok.</p>
  return <>{children}</>
}
