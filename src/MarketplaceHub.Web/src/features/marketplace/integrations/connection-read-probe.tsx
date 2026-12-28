import type { ComponentType } from 'react'
import { useIsHostWorkspace } from '../../host-workspace'
import { HepsiburadaListingProbeButton } from './hepsiburada-listing-probe'
import { PttAvmRestProbeButton } from './pttavm-rest-probe'

// The read-only trial a marketplace has in its connection window; most have none. Hepsiburada's sets the page size of the store's
// listing reads: the installation's own workspace alone has it.
const hostOnly = new Set(['HEPSIBURADA'])
const probes: Record<string, ComponentType<{ connectionId: string }> | undefined> = {
  HEPSIBURADA: HepsiburadaListingProbeButton,
  PTTAVM: PttAvmRestProbeButton
}

export function ConnectionReadProbeButton({ platformCode, connectionId }: { platformCode: string; connectionId: string }) {
  const isHost = useIsHostWorkspace()
  const Probe = hostOnly.has(platformCode) && !isHost ? undefined : probes[platformCode]
  return Probe ? <Probe connectionId={connectionId} /> : null
}
