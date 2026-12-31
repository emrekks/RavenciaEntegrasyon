import { Fragment, useState } from 'react'
import { Link } from 'react-router'
import { UiIcon } from '../../shared/components/UiIcon'
import { PlatformSquareMark } from '../../shared/platform-square-mark'
import { sinceLine } from './tenant-problem-text'
import { ownTodo, problemIcon, problemKey, problemText, solverLabel, type TenantProblem, type TenantStore } from './tenant-problems'
import './tenant-window.css'

export type ProblemStep = { kind: 'unlock'; owner: { userId: string; displayName: string } } | { kind: 'tell'; problem: TenantProblem }

/** Dikkat İsteyenler: the problems on the left, the chosen one on the right; on a phone it opens under its own row. */
export function TenantProblems({ problems, stores, onStep }: { problems: readonly TenantProblem[]; stores: readonly TenantStore[]; onStep: (step: ProblemStep) => void }) {
  const [picked, setPicked] = useState('')
  const chosen = problems.find(problem => problemKey(problem) === picked) ?? problems[0]
  // The rows keep their height beside a taller detail: what is left over goes to the row after the last one.
  return <div className="tw-focus" style={{ gridTemplateRows: `repeat(${problems.length}, auto) 1fr` }}>
    {problems.map(problem => {
      const [key, on] = [problemKey(problem), problem === chosen]
      return <Fragment key={key}>
        <button type="button" className={`tw-pick${on ? ' is-on' : ''}`} aria-current={on || undefined} onClick={() => setPicked(key)}><span>
          {problem.platformCode ? <PlatformSquareMark code={problem.platformCode} size="sm" /> : <span className="tw-icon"><UiIcon name={problemIcon(problem.kind)} /></span>}
          <span><span className="pt-name">{problemText(problem, stores).title}</span><span className="pt-sub">{solverLabel(problem)}</span></span><UiIcon name="chevronRight" />
        </span></button>
        {on && <ProblemDetail problem={problem} stores={stores} onStep={onStep} />}
      </Fragment>
    })}
  </div>
}

function ProblemDetail({ problem, stores, onStep }: { problem: TenantProblem; stores: readonly TenantStore[]; onStep: (step: ProblemStep) => void }) {
  const text = problemText(problem, stores)
  const { ownerUserId, notice } = problem
  const canUnlock = problem.kind === 'OWNER_LOCKED' && ownerUserId
  return <div className="tw-detail">
    <h4>{text.title}</h4>
    <dl>
      <div><dt>Ne Oldu</dt><dd>{text.why}</dd></div>
      <div><dt>Ne Yapılacak</dt><dd>{(problem.href && ownTodo(problem.href)) || text.todo}</dd></div>
      {problem.since && <div><dt>Ne Zamandır</dt><dd>{sinceLine(problem.since)}</dd></div>}
      {notice?.sentAt && <div><dt>Firmaya Bildirildi</dt><dd>{sinceLine(notice.sentAt).replace(/’\S+ beri$/, '')}. 12 saat geçince yeniden bildirebilirsin.</dd></div>}
    </dl>
    {(canUnlock || problem.href || (notice && !notice.sentAt)) && <span className="tw-acts">
      {canUnlock && <button type="button" className="ss-btn is-xs is-primary" onClick={() => onStep({ kind: 'unlock', owner: { userId: ownerUserId, displayName: problem.ownerName ?? 'Sahip' } })}>Kilidi Aç</button>}
      {problem.href && <Link className="ss-btn is-xs is-primary" to={problem.href}>Panelimde Aç</Link>}
      {notice && !notice.sentAt && <button type="button" className="ss-btn is-xs is-primary" onClick={() => onStep({ kind: 'tell', problem })}>Firmaya Bildir</button>}
    </span>}
  </div>
}

/** What the firm will read in its bell, word for word. */
export function NoticePreview({ problem }: { problem: TenantProblem }) {
  return <div className="tw-preview"><span className="tw-icon"><UiIcon name="bell" /></span><span><span className="pt-name">{problem.notice?.title}</span><span className="pt-sub">{problem.notice?.message}</span></span></div>
}
