import { renderToStaticMarkup } from 'react-dom/server'
import { describe, expect, it } from 'vitest'
import { ProductImportRuns } from './ProductImportRuns'

type Run = Parameters<typeof ProductImportRuns>[0]['jobs'][number]
const store = { id: 'store', platformCode: 'HEPSIBURADA', displayName: 'Mağazam' }
const run = (values: Partial<Run>) => ({ id: 'run', connectionId: 'store', status: 'RETRY_SCHEDULED', lastErrorCode: null, progressLabel: null, progressReceived: 0,
  progressTotal: null, progressPercent: null, progressProcessed: 0, progressSkipped: 0, progressFailed: 0, ...values }) as Run
const shown = (jobs: Run[]) => renderToStaticMarkup(<ProductImportRuns jobs={jobs} connections={[store]} stopping={false} onStop={() => {}} />)

describe('ProductImportRuns', () => {
  it('says what a waiting import waits for, without counts of zero', () => {
    const html = shown([run({ lastErrorCode: 'INITIAL_SYNC_PENDING' })])
    expect(html).toContain('Sırada, mağazanın ilk okuması bitince başlayacak')
    expect(html).toContain('Durdur')
    expect(html).not.toMatch(/Alınan|progressbar/)
  })
  it('shows the counts of a running one', () => {
    const html = shown([run({ status: 'LEASED', progressReceived: 1200, progressProcessed: 900, progressTotal: 1800, progressLabel: '1,200 / 1,800 · Eşlenen 900' })])
    expect(html).toMatch(/Alınan <b[^>]*>1\.200/)
    expect(html).toMatch(/Eşlenen <b[^>]*>900/)
    expect(html).toContain('%50')
  })
  it('shows nothing while no import is open', () => expect(shown([])).toBe(''))
})
