import { useQuery } from '@tanstack/react-query'
import { hubApi } from '../../../shared/api'
import type { ApiAnswer } from '../../../shared/api/api-answer'
import { queryKeys } from '../../../shared/api/query-keys'
import { ErrorBox } from '../../../shared/components'
import { writeHoldMessages } from './write-hold'

// Nothing while the writes go; one line per reason when something the screen shows nowhere else holds them.
export function WriteHoldNotice({ connectionId }: { connectionId: string }) {
  const diagnosis = useQuery({
    queryKey: queryKeys.writePermission(connectionId),
    queryFn: ({ signal }) => hubApi<ApiAnswer<'getConnectionsByIdWritePermission'>>(`/connections/${connectionId}/write-permission`, { signal }),
    staleTime: 30_000,
    refetchOnMount: 'always'
  })
  if (diagnosis.isError) return <ErrorBox error={diagnosis.error} onRetry={() => void diagnosis.refetch()} />
  const messages = writeHoldMessages(diagnosis.data?.lines ?? [])
  return messages.length ? <div className="connection-auth-alert is-warning" role="alert"><div>{messages.map(message => <p key={message}>{message}</p>)}</div></div> : null
}
