import { afterEach, expect, it, vi } from 'vitest'
import { byText, cleanup, click, flush, render } from '../../../test/render'
import { downloadCsv } from '../report-format'
import { CsvButton } from './report-parts'

vi.mock('../report-format', async importOriginal => ({ ...(await importOriginal<typeof import('../report-format')>()), downloadCsv: vi.fn(async () => undefined) }))
afterEach(cleanup)

it('saves what the content gives at the click, and says so each time the file could not be saved', async () => {
  const { host } = render(<CsvButton name="rapor.csv" content={() => 'a;b'} />)
  const button = byText(host, 'button', 'CSV')
  click(button)
  await flush()
  expect(downloadCsv).toHaveBeenCalledWith('rapor.csv', 'a;b')
  expect(host.querySelector('[role="alert"]')).toBeNull()
  vi.mocked(downloadCsv).mockRejectedValue(new Error('x'))
  for (let attempt = 0; attempt < 2; attempt += 1) {
    click(button)
    expect(host.querySelector('[role="alert"]')).toBeNull()
    await flush()
    expect(host.querySelector('[role="alert"]')?.textContent).toBe('Dosya Kaydedilemedi')
  }
})
