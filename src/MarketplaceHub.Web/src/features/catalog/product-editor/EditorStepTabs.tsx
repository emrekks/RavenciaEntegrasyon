// The editor's step tabs: numbered underline tabs (.rv-tabs.rv-view-tabs), each clickable, arrow keys moving between them.
// A step holding a red field carries its count in a red boxed badge like the tabs' counts. The tab text is the step's name, its short
// name when the bar is narrow, and only the number on a phone's tabs that are not selected (design-step3-navigation.css).
import type { KeyboardEvent } from 'react'
import { EDITOR_STEPS, type EditorWizardStep } from './editor-steps'

export function EditorStepTabs({ step, onStep, errors, ariaLabel, steps = EDITOR_STEPS }: {
  // The steps shown: the form's window over a publish window has no publish step.
  steps?: typeof EDITOR_STEPS
  step: EditorWizardStep; onStep: (step: EditorWizardStep) => void; errors: Record<EditorWizardStep, number>; ariaLabel: string }) {
  function onKeyDown(event: KeyboardEvent<HTMLButtonElement>, from: EditorWizardStep) {
    const count = steps.length
    const target = event.key === 'ArrowRight' ? from % count + 1 : event.key === 'ArrowLeft' ? (from + count - 2) % count + 1 : event.key === 'Home' ? 1 : event.key === 'End' ? count : 0
    if (!target) return
    event.preventDefault()
    onStep(target as EditorWizardStep)
    event.currentTarget.parentElement?.querySelector<HTMLButtonElement>(`[data-step="${target}"]`)?.focus()
  }
  return <div className="product-add-steptabs rv-tabs rv-view-tabs" role="tablist" aria-label={ariaLabel}>
    {steps.map(item => {
      const active = item.step === step
      const errorCount = errors[item.step]
      return <button key={
        item.step
      }
        type="button"
        role="tab"
        data-step={
        item.step
      }
        className={
        `${active ? 'is-active' : ''}${errorCount ? ' has-errors' : ''}`.trim() || undefined
      }
        aria-selected={
        active
      }
        tabIndex={
        active ? 0 : -1
      }
        aria-label={
        `${item.step}. ${item.label}${errorCount ? `, ${errorCount} hata` : ''}`
      }
        onClick={
        () => onStep(item.step)
      }
        onKeyDown={
        event => onKeyDown(event, item.step)
      }>
        <span className="rv-tab-label">
          <span className="rv-step-num">{item.step}</span>
          <span className="product-step-label"><span className="product-step-label-long">{item.label}</span><span className="product-step-label-short" aria-hidden="true">{item.short}</span></span>
        </span>
        {errorCount > 0 && <span className="product-step-errors" aria-hidden="true">{errorCount}</span>}
      </button>
    })}
  </div>
}
