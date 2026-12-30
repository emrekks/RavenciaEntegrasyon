import { useQuery } from '@tanstack/react-query'
import { hubApi } from '../../../shared/api'
import type { ApiAnswer } from '../../../shared/api/api-answer'
import { queryKeys } from '../../../shared/api/query-keys'
import { LoadingState } from '../../../shared/components'
import { TextWithContact } from '../../../shared/platform-contact'
import { SettingsCallout, SettingsPaneHead } from '../settings-ui'
import '../../platform/platform.css'

type OwnPackage = ApiAnswer<'getSettingsPackage'>
type Part = 'stores' | 'products' | 'users' | 'storageBytes'

const gigabyte = 1024 ** 3
const count = (value: number) => value.toLocaleString('tr-TR')
/** One decimal below ten, so a workspace with a few pictures does not read as an empty one. */
const gigabytes = (bytes: number) => (bytes / gigabyte).toLocaleString('tr-TR', { maximumFractionDigits: bytes < 10 * gigabyte ? 1 : 0 })

// What each number counts, as the server counts it when it refuses the next one (TenantQuotas.UsedAsync).
const parts: ReadonlyArray<{ key: Part; label: string; hint: string }> = [
  { key: 'stores', label: 'Mağaza', hint: 'Fatura sağlayıcısı da sayılır.' },
  { key: 'products', label: 'Ürün', hint: 'Her renk kartı bir ürün sayılır; arşiv sayılmaz.' },
  { key: 'users', label: 'Kullanıcı', hint: 'Yanıt bekleyen davetler de sayılır.' },
  { key: 'storageBytes', label: 'Dosya Alanı', hint: 'Dolunca yalnız yeni görsel eklenemez.' }
]

// Ayarlar › Paketim, for every role of a workspace that has a package: what it allows and how much of it is used. Nothing is changed here.
export function PackageSection() {
  const query = useQuery({ queryKey: queryKeys.ownPackage(), queryFn: ({ signal }) => hubApi<OwnPackage>('/settings/package', { signal }), staleTime: 0, retry: false })
  return <>
    <SettingsPaneHead section="package" />
    <div className="ss-stack">
      {query.isPending ? <LoadingState>Paket yükleniyor…</LoadingState> : !query.data ? <SettingsCallout tone="danger" role="alert">{query.error instanceof Error ? query.error.message : 'Paket alınamadı.'}</SettingsCallout> : <>
        <p>Paket: <b>{query.data.packageName}</b></p>
        <dl className="pt-cards">{parts.map(part => {
          const { used, limit } = query.data[part.key]
          const full = used >= limit
          return <div key={part.key} className={full ? 'is-bad' : undefined}>
            <dt>{part.label}{full && <span className="ss-tag is-bad">Dolu</span>}</dt>
            <dd>{part.key === 'storageBytes' ? gigabytes(used) : count(used)} <small>/ {part.key === 'storageBytes' ? `${gigabytes(limit)} GB` : count(limit)}</small></dd>
            <dd className="pt-hint">{part.hint}</dd>
          </div>
        })}</dl>
        <SettingsCallout icon="info"><TextWithContact text="Paketinizi büyütmek için yazılımın yöneticisiyle görüşün." /></SettingsCallout>
      </>}
    </div>
  </>
}
