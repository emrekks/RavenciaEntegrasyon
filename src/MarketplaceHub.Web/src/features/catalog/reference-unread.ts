import { ApiRequestError } from '../../shared/api'

/** The store's category or value list was never read; any other failure means it could not be read this time. */
export const referenceListMissing = (reason: unknown) => reason instanceof ApiRequestError && reason.code === 'REFERENCE_SNAPSHOT_UNAVAILABLE'
