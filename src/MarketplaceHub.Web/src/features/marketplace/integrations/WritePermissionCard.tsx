import { useQuery } from '@tanstack/react-query'
import { hubApi } from '../../../shared/api'
import type { ApiAnswer } from '../../../shared/api/api-answer'
import { queryKeys } from '../../../shared/api/query-keys'
import { Busy, ErrorBox, TitleHint } from '../../../shared/components'
import { MappingStateGlyph } from '../shared'
import { writePermissionDetail, writePermissionGlyph, writePermissionStateLabel } from './write-permission'

// Yazma Durumu (ARC-012, read-only): per write of the connection, whether it would go now and every gate that holds it.
// It changes nothing; the switches above stay where they are set.
export function WritePermissionCard({ connectionId }: { connectionId: string }) {
  const diagnosis = useQuery({
    queryKey: queryKeys.writePermission(connectionId),
    queryFn: ({ signal }) => hubApi<ApiAnswer<'getConnectionsByIdWritePermission'>>(`/connections/${connectionId}/write-permission`, { signal }),
    staleTime: 30_000,
    refetchOnMount: 'always'
  })
  const lines = Array.isArray(diagnosis.data?.lines) ? diagnosis.data.lines : null
  return <div className="cs-card" aria-label="Yazma Durumu">
    <p className="cs-label">Yazma Durumu<TitleHint label="Yazma Durumu">Her satır, o yazmanın şu an pazaryerine gidip gitmeyeceğini ve tutuyorsa hangi anahtarların tuttuğunu gösterir. Gönderim anına bağlı kontroller (sipariş okuması gibi) “Gönderim Anında Kontrol Edilir” olarak görünür.</TitleHint>
    </p>
    {diagnosis.isLoading ? <Busy text="Yazma durumu okunuyor…" /> : diagnosis.isError ? <ErrorBox error={diagnosis.error} onRetry={() => void diagnosis.refetch()} /> : lines ? <>
      {lines.map(line => {
        const detail = writePermissionDetail(line)
        return <div className="cs-issue" key={line.key} data-write-line={line.key} data-state={line.state}>
          <MappingStateGlyph state={writePermissionGlyph(line.state)} label={writePermissionStateLabel(line.state)} />
          <div><b>{line.label}: {writePermissionStateLabel(line.state)}</b>{detail ? <small>{detail}</small> : null}</div>
        </div>
      })}
      {diagnosis.data?.note ? <p className="cs-empty">{diagnosis.data.note}</p> : null}
    </> : null}
  </div>
}
