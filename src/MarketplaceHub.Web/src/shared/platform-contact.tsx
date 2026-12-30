import { useQuery, type QueryClient } from '@tanstack/react-query'
import { api } from './api'
import type { ApiAnswer } from './api/api-answer'
import { queryKeys } from './api/query-keys'

// How whoever runs the panel is reached, as Admin Paneli has it written: one public line, null while there is none. It is asked for only
// where a text sends the person there, so no other screen makes a request for it; when it cannot be read the text stands as it is.
const contactQuery = {
  queryKey: queryKeys.platformContact(),
  queryFn: async ({ signal }: { signal?: AbortSignal }) => (await api<ApiAnswer<'getAuthContact'>>('/contact', { signal })).text ?? null,
  staleTime: 60_000,
  retry: false
}

export function withContact(text: string, contact: string | null | undefined) {
  return contact ? `${text} İletişim: ${contact}` : text
}

/** For a message made outside a component's drawing. */
export const readPlatformContact = (client: QueryClient) => client.fetchQuery(contactQuery).catch(() => null)

export const usePlatformContact = () => useQuery(contactQuery).data ?? null

/** A text that sends the person to whoever runs the panel, with the contact after it when there is one. */
export function TextWithContact({ text }: { text: string }) {
  return <>{withContact(text, usePlatformContact())}</>
}
