import { ApiRequestError } from '../../shared/api'

export type ReturnSyncConnection = { id: string; platformCode: string; status: string }
export type ReturnSyncResult = { succeeded: number; failed: number }

export function activeReturnSyncConnections<T extends ReturnSyncConnection>(connections: T[]) {
  return connections.filter(connection =>
    (connection.platformCode === 'TRENDYOL' || connection.platformCode === 'HEPSIBURADA' || connection.platformCode === 'N11' || connection.platformCode === 'PAZARAMA' || connection.platformCode === 'PTTAVM' || connection.platformCode === 'SHOPIFY')
    && (connection.status === 'ACTIVE' || connection.status === 'VERIFIED'))
}

export async function enqueueReturnSyncs<T extends ReturnSyncConnection>(
  connections: T[],
  enqueue: (connection: T) => Promise<unknown>
): Promise<ReturnSyncResult> {
  if (connections.length === 0) throw new Error('Aktif veya doğrulanmış bir iade bağlantısı bulunamadı.')

  const results = await Promise.allSettled(connections.map(enqueue))
  const succeeded = results.filter(result => result.status === 'fulfilled').length
  const failed = results.length - succeeded
  // A store read a moment ago says how many minutes are left (ManualReadWait on the server).
  const early = results.find(result => result.status === 'rejected' && result.reason instanceof ApiRequestError && result.reason.code === 'READ_TOO_SOON')
  if (succeeded === 0) throw early?.status === 'rejected' ? early.reason : new Error('Hiçbir iade bağlantısında eşitleme başlatılamadı.')
  return { succeeded, failed }
}
