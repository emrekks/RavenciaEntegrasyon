import type { ComponentType } from 'react'
import { useIsHostWorkspace } from '../../host-workspace'
import { HepsiburadaListingProbeButton } from './hepsiburada-listing-probe'
import { PttAvmRestProbeButton } from './pttavm-rest-probe'

// The read-only trial a marketplace has in its connection window; most have none. Hepsiburada's sets the page size of the store's
// listing reads: the installation's own workspace alone has it.
const probes: Record<string, { Button: ComponentType<{ connectionId: string }>; hostOnly?: true } | undefined> = {
  HEPSIBURADA: { Button: HepsiburadaListingProbeButton, hostOnly: true },
  PTTAVM: { Button: PttAvmRestProbeButton }
}

export function ConnectionReadProbeButton({ platformCode, connectionId }: { platformCode: string; connectionId: string }) {
  const isHost = useIsHostWorkspace()
  const probe = probes[platformCode]
  return probe && (isHost || !probe.hostOnly) ? <probe.Button connectionId={connectionId} /> : null
}
