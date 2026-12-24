import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { installNativeLinkHandling, nativeFailureMessage, openExternal, openPanelDocument, printHtml, printPage, reportNativeFailure, subscribeNativeFailures } from './native-windows'
import { saveFailedMessage } from './save-file'

const documentPath = '/api/v1/invoices/1/documents/latest/content'
const secretLink = 'https://kargo.example/x?token=gizli'

const open = vi.fn<typeof window.open>(() => null)
const pagePrint = vi.fn()
const shellPrint = vi.fn(async () => undefined)
const shellPrintHtml = vi.fn(async (_options: { html: string }) => undefined)
const writeFile = vi.fn(async (_options: { path: string; data: string }) => ({ uri: 'file:///x' }))
const share = vi.fn(async () => ({}))
const server = vi.fn(async (_url: string): Promise<Response> => new Response('%PDF'))
let removers: Array<() => void>

function stubShell(shellPlugin: Record<string, unknown> = { print: shellPrint, printHtml: shellPrintHtml }) {
  vi.stubGlobal('Capacitor', {
    Plugins: { RavenciaShell: shellPlugin, Filesystem: { writeFile, deleteFile: async () => undefined, rmdir: async () => undefined }, Share: { share } },
    isNativePlatform: () => true
  })
}
const answer = (disposition?: string) => server.mockResolvedValueOnce(new Response('%PDF', { headers: disposition ? { 'Content-Disposition': disposition } : {} }))
/** The names files were written under, without their per-save folder. */
const savedNames = () => writeFile.mock.calls.map(([options]) => options.path.replace(/^[^/]+\//, ''))

beforeEach(() => {
  removers = []
  vi.stubGlobal('open', open); vi.stubGlobal('print', pagePrint); vi.stubGlobal('fetch', server)
})
afterEach(() => {
  removers.forEach(remove => remove())
  document.body.replaceChildren()
  vi.clearAllMocks(); vi.restoreAllMocks(); vi.unstubAllGlobals()
})

describe('in a browser', () => {
  it('opens another site and a panel document in a new tab', async () => {
    openExternal(secretLink)
    await openPanelDocument(documentPath, 'fatura.pdf')
    expect(open.mock.calls).toEqual([[secretLink, '_blank', 'noopener'], [documentPath, '_blank', 'noopener']])
    expect(server).not.toHaveBeenCalled()
  })
  it('prints the page within the click itself', async () => {
    const printed = printPage()
    expect(pagePrint).toHaveBeenCalledOnce()
    await expect(printed).resolves.toBe(true)
  })
  it('prints a document from a popup that prints itself', async () => {
    const steps: string[] = []
    const popup = { document: { write: (html: string) => steps.push(html), close: () => steps.push('close') }, focus: () => steps.push('focus'), print: () => steps.push('print') }
    open.mockReturnValueOnce(popup as unknown as Window)
    await expect(printHtml('<p>etiket</p>')).resolves.toBe(true)
    expect(open).toHaveBeenCalledExactlyOnceWith('', '_blank', 'popup,width=760,height=650')
    expect(steps).toEqual(['<p>etiket</p>', 'close', 'focus', 'print'])
  })
  it('says that nothing was printed when the popup is blocked', () => expect(printHtml('<p></p>')).resolves.toBe(false))
  it('listens to no clicks', () => {
    const listen = [vi.spyOn(document, 'addEventListener'), vi.spyOn(document.documentElement, 'addEventListener'), vi.spyOn(window, 'addEventListener')]
    installNativeLinkHandling(vi.fn())()
    for (const spy of listen) expect(spy).not.toHaveBeenCalled()
  })
})

describe('in the app', () => {
  beforeEach(() => stubShell())

  it('hands another site to iOS and leaves its address nowhere else', () => {
    const logs = (['log', 'info', 'warn', 'error', 'debug'] as const).map(level => vi.spyOn(console, level))
    const store = vi.spyOn(Storage.prototype, 'setItem')
    const address = window.location.href
    openExternal(secretLink)
    expect(open).toHaveBeenCalledExactlyOnceWith(secretLink, '_blank', 'noopener')
    for (const spy of [...logs, store]) expect(spy).not.toHaveBeenCalled()
    expect(window.location.href).toBe(address)
  })

  it('reads a panel document with the session and saves it under the name the server gives', async () => {
    answer("attachment; filename=fatura.pdf; filename*=UTF-8''fatura%20%C3%B6rnek.pdf")
    await openPanelDocument(documentPath, 'yedek.pdf')
    expect(server).toHaveBeenCalledExactlyOnceWith(documentPath, expect.objectContaining({ credentials: 'same-origin' }))
    expect(savedNames()).toEqual(['fatura örnek.pdf'])
    expect(share).toHaveBeenCalledOnce()
    expect(open).not.toHaveBeenCalled()
  })
  it('uses the given name when the server names none, and saves nothing when the server refuses', async () => {
    answer()
    await openPanelDocument(documentPath, 'yedek.pdf')
    expect(savedNames()).toEqual(['yedek.pdf'])
    server.mockResolvedValueOnce(new Response(JSON.stringify({ title: 'Belge bulunamadı.' }), { status: 404 }))
    await expect(openPanelDocument(documentPath, 'yedek.pdf')).rejects.toThrow('Belge bulunamadı.')
    expect(writeFile).toHaveBeenCalledOnce()
  })

  it('prints through the shell', async () => {
    await expect(printPage()).resolves.toBe(true)
    await expect(printHtml('<p>etiket</p>')).resolves.toBe(true)
    expect(shellPrint).toHaveBeenCalledOnce()
    expect(shellPrintHtml).toHaveBeenCalledExactlyOnceWith({ html: '<p>etiket</p>' })
    expect(pagePrint).not.toHaveBeenCalled()
    expect(open).not.toHaveBeenCalled()
  })
  it('rejects when the shell could not print', async () => {
    shellPrint.mockRejectedValueOnce(new Error('no printer'))
    await expect(printPage()).rejects.toThrow('no printer')
  })
  it('takes the browser way in a build without the print plugin and does not claim it printed', async () => {
    stubShell({})
    await expect(printPage()).resolves.toBe(false)
    expect(pagePrint).toHaveBeenCalledOnce()
    await expect(printHtml('<p></p>')).resolves.toBe(false)
  })
})

describe('the link handler of the app', () => {
  const navigate = vi.fn()
  beforeEach(() => { stubShell(); removers.push(installNativeLinkHandling(navigate)) })

  /** Clicks a link's inner element; true when the web view was kept from following the link. */
  function click(html: string) {
    document.body.innerHTML = html
    // jsdom follows no links and says so on the console; the listener under test has already run by then.
    let prevented = false
    const last = (event: Event) => { prevented = event.defaultPrevented; event.preventDefault() }
    window.addEventListener('click', last, { once: true })
    document.querySelector<HTMLElement>('b')!.click()
    window.removeEventListener('click', last)
    return prevented
  }

  it('opens a panel page in place', () => {
    expect(click('<a target="_blank" href="/orders?status=NEW#a"><b>x</b></a>')).toBe(true)
    expect(navigate).toHaveBeenCalledExactlyOnceWith('/orders?status=NEW#a')
    expect(open).not.toHaveBeenCalled()
  })
  it('sends another site to openExternal', () => {
    expect(click(`<a target="_blank" href="${secretLink}"><b>x</b></a>`)).toBe(true)
    expect(open).toHaveBeenCalledExactlyOnceWith(secretLink, '_blank', 'noopener')
    expect(navigate).not.toHaveBeenCalled()
  })
  it.each([
    ['a new-tab document', `<a target="_blank" href="${documentPath}"><b>x</b></a>`, documentPath, 'content'],
    ['a same-window file', '<a href="/api/v1/reports/7/lines.csv"><b>x</b></a>', '/api/v1/reports/7/lines.csv', 'lines.csv'],
    ['a download link with a query', '<a href="/api/v1/products/transfer/export.xlsx?missing=cost" download><b>x</b></a>', '/api/v1/products/transfer/export.xlsx?missing=cost', 'export.xlsx']
  ])('saves %s, named by its path when nothing else names it', async (_case, html, path, name) => {
    expect(click(html)).toBe(true)
    await vi.waitFor(() => expect(savedNames()).toEqual([name]))
    expect(server).toHaveBeenCalledExactlyOnceWith(path, expect.anything())
    expect(navigate).not.toHaveBeenCalled()
  })
  it('names the file by the download attribute first, then by the server', async () => {
    answer('attachment; filename="sunucu.pdf"')
    click(`<a href="${documentPath}" download="secilen.pdf"><b>x</b></a>`)
    await vi.waitFor(() => expect(savedNames()).toEqual(['secilen.pdf']))
    answer('attachment; filename="sunucu.pdf"')
    click(`<a href="${documentPath}" download><b>x</b></a>`)
    await vi.waitFor(() => expect(savedNames()).toEqual(['secilen.pdf', 'sunucu.pdf']))
  })
  it.each([
    ['a link inside the panel', '<a href="/orders"><b>x</b></a>'],
    ['a mail address', '<a target="_blank" href="mailto:a@example.com"><b>x</b></a>'],
    ['a server address outside /api/v1', '<a href="/api/other/x"><b>x</b></a>'],
    ['a server address outside /api/v1 for a new tab', '<a target="_blank" href="/api/other/x"><b>x</b></a>'],
    ['a link the page opens itself', '<a target="_blank" data-opens-in-page href="/api/v1/files/x/content"><b>x</b></a>'],
    ['a button', '<button><b>x</b></button>']
  ])('leaves %s alone', (_case, html) => {
    expect(click(html)).toBe(false)
    for (const spy of [navigate, open, server]) expect(spy).not.toHaveBeenCalled()
  })
  it('leaves alone a link inside text being edited (the product description)', () => {
    // jsdom has no isContentEditable: the inherited value is stated here.
    const editable = vi.fn(() => true)
    Object.defineProperty(HTMLElement.prototype, 'isContentEditable', { configurable: true, get: editable })
    try {
      expect(click(`<div contenteditable="true"><a target="_blank" href="${secretLink}"><b>x</b></a></div>`)).toBe(false)
      expect(click(`<div contenteditable="true"><a href="${documentPath}"><b>x</b></a></div>`)).toBe(false)
    } finally { Reflect.deleteProperty(HTMLElement.prototype, 'isContentEditable') }
    for (const spy of [navigate, open, server]) expect(spy).not.toHaveBeenCalled()
  })
  it('ignores a second tap on a document still being fetched or shared, and takes the next one', async () => {
    const link = `<a href="${documentPath}"><b>x</b></a>`
    let respond!: (response: Response) => void
    let closeSheet!: () => void
    server.mockImplementationOnce(() => new Promise(resolve => { respond = resolve }))
    share.mockImplementationOnce(() => new Promise(resolve => { closeSheet = () => resolve({}) }))
    click(link)
    expect(click(link)).toBe(true)
    expect(server).toHaveBeenCalledOnce()
    respond(new Response('%PDF'))
    await vi.waitFor(() => expect(share).toHaveBeenCalledOnce())
    click(link)
    expect(server).toHaveBeenCalledOnce()
    closeSheet()
    await vi.waitFor(() => { click(link); expect(server).toHaveBeenCalledTimes(2) })
    await vi.waitFor(() => expect(share).toHaveBeenCalledTimes(2))
  })
  it('takes a document again after it failed', async () => {
    const told = vi.fn()
    removers.push(subscribeNativeFailures(told))
    server.mockRejectedValueOnce(new TypeError('Load failed'))
    click(`<a href="${documentPath}"><b>x</b></a>`)
    await vi.waitFor(() => expect(told).toHaveBeenCalledOnce())
    click(`<a href="${documentPath}"><b>x</b></a>`)
    await vi.waitFor(() => expect(share).toHaveBeenCalledOnce())
  })
  it('leaves alone the tap that only closes an open menu (useDismissable swallows it on the document)', () => {
    const swallow = (event: Event) => { event.stopPropagation(); event.preventDefault() }
    document.addEventListener('click', swallow, { capture: true, once: true })
    click('<a target="_blank" href="/orders"><b>x</b></a>')
    expect(navigate).not.toHaveBeenCalled()
  })
  it('still sees a click the page stops from bubbling', () => {
    document.body.addEventListener('click', event => event.stopPropagation(), { once: true })
    click('<a target="_blank" href="/orders"><b>x</b></a>')
    expect(navigate).toHaveBeenCalledOnce()
  })
  it('listens no more once removed', () => {
    removers.pop()!()
    expect(click('<a target="_blank" href="/orders"><b>x</b></a>')).toBe(false)
  })
  it('tells when a document could not be saved, and stays quiet when its share sheet is closed (F2-2)', async () => {
    const told = vi.fn()
    removers.push(subscribeNativeFailures(told))
    share.mockRejectedValueOnce(new Error('Share canceled')).mockRejectedValueOnce(new Error('disk full'))
    click(`<a href="${documentPath}"><b>x</b></a>`)
    await vi.waitFor(() => expect(share).toHaveBeenCalledOnce())
    await new Promise(resolve => setTimeout(resolve, 20))
    expect(told).not.toHaveBeenCalled()
    click(`<a href="${documentPath}"><b>x</b></a>`)
    await vi.waitFor(() => expect(told).toHaveBeenCalledExactlyOnceWith(saveFailedMessage))
  })
})

describe('the notice of a failure', () => {
  it('shows the wording of the panel only, never the text of a foreign error', () => {
    const told = vi.fn()
    removers.push(subscribeNativeFailures(told))
    reportNativeFailure(new TypeError(`Load failed: ${secretLink}`))
    expect(told).toHaveBeenCalledExactlyOnceWith(nativeFailureMessage)
  })
})
