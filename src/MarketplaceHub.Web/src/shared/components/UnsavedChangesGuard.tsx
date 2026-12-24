import { useContext, useEffect, useRef, type RefObject } from 'react'
import { UNSAFE_DataRouterContext, useBlocker, type BlockerFunction } from 'react-router'
import { RrModal } from '../ui/rr-components'

// Holds back in-app navigation (menu, links, back button) while a form has unsaved edits and asks first; a reload or
// closing the tab is the page's own beforeunload warning. Navigation that stays on the same path (a tab or a filter
// in the address) is held back only where it drops the form too (search).

type GuardProps = {
  /** The form holds edits that leaving would lose. */
  when: boolean
  title?: string
  message?: string
  /** The form is gone once the address's query changes as well (a settings section of its own). */
  search?: boolean
  /** Set to true right before a navigation the screen makes itself (after a save) so it is not asked about. */
  allowNavigationRef?: RefObject<boolean>
}

/** Renders nothing outside a data router (tests with MemoryRouter), where useBlocker is not available. */
export function UnsavedChangesGuard(props: GuardProps) {
  const inDataRouter = useContext(UNSAFE_DataRouterContext) != null
  return inDataRouter ? <NavigationBlocker {...props} /> : null
}

export function shouldBlockNavigation(when: boolean, { currentLocation, nextLocation }: Parameters<BlockerFunction>[0], search = false) {
  return when && (currentLocation.pathname !== nextLocation.pathname || search && currentLocation.search !== nextLocation.search)
}

function NavigationBlocker({ when, allowNavigationRef, search, title = 'Kaydedilmemiş Değişiklikler', message = 'Formda kaydedilmemiş değişiklikler var. Sayfadan çıkarsanız bu değişiklikler kaybolur.' }: GuardProps) {
  // Read at navigation time, so a save that navigates right after it finished is not held back by a stale render.
  const whenRef = useRef(when)
  useEffect(() => { whenRef.current = when }, [when])
  const blocker = useBlocker(args => shouldBlockNavigation(whenRef.current && !allowNavigationRef?.current, args, search))
  // The edits were saved or dropped while the question was open: let the navigation go on.
  useEffect(() => { if (blocker.state === 'blocked' && !when) blocker.proceed() }, [blocker, when])
  if (blocker.state !== 'blocked') return null
  return <RrModal title={title} size="sm" onClose={() => blocker.reset()} foot={<>
    <span className="rr-note" />
    <button type="button" className="rr-btn" onClick={() => blocker.reset()} data-autofocus>Sayfada Kal</button>
    <button type="button" className="rr-btn rr-solid" onClick={() => blocker.proceed()}>Değişiklikleri Bırak</button>
  </>}><p className="rr-lead">{message}</p></RrModal>
}
