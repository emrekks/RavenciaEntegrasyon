import { useEffect } from 'react'
import { shouldLoadTowardsPage } from './job-list-query'

type ServerPages = {
  hasNextPage: boolean
  isFetching: boolean
  isFetchingNextPage: boolean
  isFetchNextPageError: boolean
  error: unknown
  fetchNextPage: () => Promise<unknown>
}

/**
 * The job list's pager reads the server itself (no "Daha Fazla Yükle", owner 13 Dec 2026): a page past the rows read so
 * far (the next arrow on the last page, Sayfaya Git, a ?sayfa=N link) or a short last page reads the next server pages
 * (shouldLoadTowardsPage). A search is matched in the browser, so with one only the asked-for page reads on. A failed
 * read stops and is said once (onError); the next arrow asks again.
 */
export function useJobListReads({ list, hidden, pageNumber, currentPage, totalPages, shownRows, pageSize, searching, loadedPages, setPageNumber, onError }: {
  list: ServerPages; hidden: boolean; pageNumber: number; currentPage: number; totalPages: number; shownRows: number; pageSize: number; searching: boolean
  loadedPages: number; setPageNumber: (page: number) => void; onError: (message: string) => void
}) {
  const moreOnServer = list.hasNextPage
  const failed = list.isFetchNextPageError
  const lastPageShort = currentPage === totalPages && shownRows < pageSize && !searching
  useEffect(() => {
    if (!hidden && shouldLoadTowardsPage(pageNumber, totalPages, moreOnServer, loadedPages, list.isFetching, lastPageShort, failed)) void list.fetchNextPage()
  }, [hidden, pageNumber, totalPages, moreOnServer, loadedPages, list, lastPageShort, failed])
  useEffect(() => {
    if (failed) onError(list.error instanceof Error ? list.error.message : 'İşlem listesinin devamı alınamadı.')
  }, [failed, list.error, onError])
  return {
    moreOnServer,
    reading: moreOnServer && (pageNumber > totalPages || list.isFetchingNextPage) && !failed,
    goToNextPage: () => {
      setPageNumber(currentPage + 1)
      if (failed) void list.fetchNextPage()
    }
  }
}
