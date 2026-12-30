import { useQuery } from '@tanstack/react-query'
import { hubApi } from '../../../shared/api'
import type { ApiAnswer } from '../../../shared/api/api-answer'
import { queryKeys } from '../../../shared/api/query-keys'
import { LoadingState } from '../../../shared/components'
import { TextWithContact } from '../../../shared/platform-contact'
import { SettingsCallout, SettingsGlyph, SettingsPaneHead } from '../settings-ui'

type OwnPackage = ApiAnswer<'getSettingsPackage'>
type Part = 'stores' | 'products' | 'users' | 'storageBytes'

const gigabyte = 1024 ** 3
const count = (value: number) => value.toLocaleString('tr-TR')
/** One decimal below ten, so a workspace with a few pictures does not read as an empty one. */
const gigabytes = (bytes: number) => (bytes / gigabyte).toLocaleString('tr-TR', { maximumFractionDigits: bytes < 10 * gigabyte ? 1 : 0 })

// What each number counts, as the server counts it when it refuses the next one (TenantQuotas.UsedAsync).
const parts: ReadonlyArray<{ key: Part; label: string; hint: string }> = [
  { key: 'stores', label: 'Mağaza', hint: 'Bağlı pazaryeri mağazaları ve fatura sağlayıcısı.' },
  { key: 'products', label: 'Ürün', hint: 'Her renk kartı bir ürün sayılır; arşivdekiler sayılmaz.' },
  { key: 'users', label: 'Kullanıcı', hint: 'Sahibi dahil; yanıt bekleyen davetler de sayılır.' },
  { key: 'storageBytes', label: 'Dosya Alanı', hint: 'Dolunca yalnız yeni görsel eklenemez; fatura, etiket ve iade kanıtı kaydedilir.' }
]

// Ayarlar › Paketim, for every role of a workspace that has a package: what it allows and how much of it is used. Nothing is changed here.
export function PackageSection() {
  const query = useQuery({ queryKey: queryKeys.ownPackage(), queryFn: ({ signal }) => hubApi<OwnPackage>('/settings/package', { signal }), staleTime: 0, retry: false })
  return <>
    <SettingsPaneHead section="package" />
    <div className="ss-body">
      {query.isPending ? <LoadingState>Paket yükleniyor…</LoadingState> : !query.data ? <SettingsCallout tone="danger" role="alert">{query.error instanceof Error ? query.error.message : 'Paket alınamadı.'}</SettingsCallout> : <>
        <div className="ss-sum">
          <div><SettingsGlyph state="done" /><span>Paket</span><span className="ss-tag is-ink">{query.data.packageName}</span></div>
          {parts.map(part => {
            const { used, limit } = query.data[part.key]
            const text = part.key === 'storageBytes' ? `${gigabytes(used)} / ${gigabytes(limit)} GB` : `${count(used)} / ${count(limit)}`
            return <div key={part.key}><SettingsGlyph state={used >= limit ? 'bad' : 'done'} /><span>{part.label}<small>{part.hint}</small></span>
              <span className={`ss-tag${used >= limit ? ' is-bad' : ''}`}>{used >= limit ? `${text}, dolu` : text}</span></div>
          })}
        </div>
        <SettingsCallout icon="info"><TextWithContact text="Paketinizi büyütmek için yazılımın yöneticisiyle görüşün." /></SettingsCallout>
      </>}
    </div>
  </>
}
