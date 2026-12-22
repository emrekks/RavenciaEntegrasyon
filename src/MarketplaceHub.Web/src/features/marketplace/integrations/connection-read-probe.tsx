import type { ComponentType } from 'react'
import { HepsiburadaListingProbeButton } from './hepsiburada-listing-probe'
import { PttAvmRestProbeButton } from './pttavm-rest-probe'

// The read-only trial a marketplace has in its connection window; most have none.
const probes: Record<string, ComponentType<{ connectionId: string }> | undefined> = {
  HEPSIBURADA: HepsiburadaListingProbeButton,
  PTTAVM: PttAvmRestProbeButton
}

export function ConnectionReadProbeButton({ platformCode, connectionId }: { platformCode: string; connectionId: string }) {
  const Probe = probes[platformCode]
  return Probe ? <Probe connectionId={connectionId} /> : null
}
