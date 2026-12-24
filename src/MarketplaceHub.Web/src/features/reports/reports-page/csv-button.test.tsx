import { afterEach, expect, it, vi } from 'vitest'
import { byText, cleanup, click, flush, render } from '../../../test/render'
import { downloadCsv } from '../report-format'
import { CsvButton, DataTable, ReportPeriodContext } from './report-parts'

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
  // The iPhone share sheet closed without choosing (F2-2).
  vi.mocked(downloadCsv).mockRejectedValue(new Error('x', { cause: new Error('Share canceled') }))
  click(button)
  await flush()
  expect(host.querySelector('[role="alert"]')).toBeNull()
})

it('names the file by the period it covers, and a column of the file by what it holds (L53-14)', async () => {
  vi.mocked(downloadCsv).mockReset().mockResolvedValue(undefined)
  const { host } = render(<ReportPeriodContext.Provider value={{ from: '2026-11-01', to: '2026-11-30' }}>
    <DataTable title="Ürünler" csvName="rapor-urunler" rows={[{ now: 5, before: 3 }]} rowKey={() => 'a'}
      columns={[{ key: 'change', header: 'Önceki Döneme Göre', value: row => row.now - row.before, csv: row => row.before, csvHeader: 'Önceki Dönemde Satılan Adet' }]} />
  </ReportPeriodContext.Provider>)
  click(byText(host, 'button', 'CSV'))
  await flush()
  const [name, content] = vi.mocked(downloadCsv).mock.calls[0]
  expect(name).toBe('rapor-urunler-2026-11-01-2026-11-30.csv')
  expect(content).toContain('"Önceki Dönemde Satılan Adet"\r\n"3"')
  expect(host.querySelector('th')?.textContent).toContain('Önceki Döneme Göre')
})
