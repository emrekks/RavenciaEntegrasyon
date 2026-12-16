import { readdirSync, readFileSync } from 'node:fs'
import { join, relative } from 'node:path'
import ts from 'typescript'
import { describe, expect, it } from 'vitest'

// iOS offers the person's own contact on a text field that reads as a name or an address. Two rules: such a field that is not
// personal ("Ürün Adı", "Yeni etiket adı") spreads notPersonalField; a personal one (sign-in and user names, "Ad Soyad", the
// label's sender) never does, the offer is wanted there.
const otherTypes = /^(checkbox|radio|file|number|date|datetime-local|time|month|week|password|email|tel|hidden|color|range|search|button|submit)$/
const contactWords = /(?<!\p{L})(ad|adı|adları|isim|ismi|başlık|başlığı|unvan|unvanı|adres|adresi|firma|şirket|şehir|name|address|company)(?!\p{L})/iu
const personalWords = /(?<!\p{L})(kullanıcı adı|ad soyad|gönderici adı|gönderici adresi|alıcı adı|müşteri adı|fatura unvanı)(?!\p{L})/iu

// The words a person (and Safari) reads: text and plain string pieces, not code, class names or help texts.
function words(node, out = []) {
  if (ts.isJsxText(node) || ts.isStringLiteral(node) || ts.isNoSubstitutionTemplateLiteral(node) || ts.isTemplateHead(node) || ts.isTemplateMiddle(node) || ts.isTemplateTail(node)) out.push(node.text)
  else if (ts.isJsxAttributes(node)) { for (const item of node.properties) if (ts.isJsxAttribute(item) && item.name.getText() === 'text' && item.initializer) words(item.initializer, out) }
  else ts.forEachChild(node, child => { words(child, out) })
  return out
}

export function nameLikeFields(name, code) {
  const source = ts.createSourceFile(name, code, ts.ScriptTarget.Latest, true, ts.ScriptKind.TSX)
  const found = { missing: [], wrong: [] }
  const visit = node => {
    if ((ts.isJsxSelfClosingElement(node) || ts.isJsxOpeningElement(node)) && /^(input|textarea)$/.test(node.tagName.getText())) {
      const attributes = new Map(node.attributes.properties.filter(ts.isJsxAttribute).map(item => [item.name.getText(), item.initializer]))
      const marked = node.attributes.properties.some(item => ts.isJsxSpreadAttribute(item) && item.expression.getText() === 'notPersonalField')
      const type = (attributes.get('type')?.getText() ?? '').replace(/['"{}\s]/g, '')
      const numeric = /numeric|decimal/.test(attributes.get('inputMode')?.getText() ?? '')
      if (!otherTypes.test(type) && !numeric && !attributes.has('readOnly')) {
        let label = node.parent
        while (label && !(ts.isJsxElement(label) && label.openingElement.tagName.getText() === 'label')) label = ts.isFunctionLike(label) && !ts.isArrowFunction(label) ? undefined : label.parent
        const text = [...['aria-label', 'placeholder'].flatMap(key => attributes.get(key) ? words(attributes.get(key)) : []), ...(label ? label.children.flatMap(child => words(child)) : [])]
          .join(' | ').replace(/([a-zçğıöşü])([A-ZÇĞİÖŞÜ])/g, '$1 $2')
        const place = `${name}:${source.getLineAndCharacterOfPosition(node.getStart()).line + 1} (${text.replace(/\s+/g, ' ').trim().slice(0, 70)})`
        if (personalWords.test(text)) { if (marked) found.wrong.push(place) }
        else if (contactWords.test(text) && !marked) found.missing.push(place)
      }
    }
    ts.forEachChild(node, visit)
  }
  visit(source)
  return found
}

const root = join(process.cwd(), 'src')
const sources = directory => readdirSync(directory, { withFileTypes: true }).flatMap(entry => {
  const full = join(directory, entry.name)
  if (entry.isDirectory()) return sources(full)
  return entry.name.endsWith('.tsx') && !entry.name.includes('.test.') ? [full] : []
})

describe('name-like field guard', () => {
  it.each([
    ['<label>Ürün Adı<input value={title} /></label>'],
    ['<label><FieldLabel text={store ? "Mağaza Adı" : "Kayıt Adı"} /><input value={name} /></label>'],
    ['<input aria-label={`${tag.name} için yeni ad`} />'],
    ['<input placeholder="SatıcıID - FirmaAdı" />'],
    ['<label><span>Bağlantı Adresi</span><input type="url" /></label>']
  ])('asks for notPersonalField on %s', code => {
    expect(nameLikeFields('a.tsx', code).missing).toHaveLength(1)
    expect(nameLikeFields('a.tsx', code.replace('<input', '<input {...notPersonalField}')).missing).toEqual([])
  })

  it.each([
    ['<label>Ad Soyad<input value={displayName} /></label>'],
    ['<label><FieldLabel text="API Kullanıcı Adı" /><input name="username" /></label>'],
    ['<label><small>Gönderici Adresi</small><textarea value={address} /></label>']
  ])('keeps the contact offer on the personal field %s', code => {
    expect(nameLikeFields('a.tsx', code)).toEqual({ missing: [], wrong: [] })
    expect(nameLikeFields('a.tsx', code.replace(/<(input|textarea)/, '<$1 {...notPersonalField}')).wrong).toHaveLength(1)
  })

  it.each([
    ['<label>Barkod<input value={item.name} /></label>'],
    ['<label>Stok Adedi<input inputMode="numeric" /></label>'],
    ['<label><small>Adet</small><input /></label>'],
    ['<input type="checkbox" aria-label="Ürün adı" />']
  ])('lets %s be', code => expect(nameLikeFields('a.tsx', code)).toEqual({ missing: [], wrong: [] }))

  it('holds the panel to both rules', () => {
    const found = sources(root).map(file => nameLikeFields(relative(root, file).replace(/\\/g, '/'), readFileSync(file, 'utf8')))
    expect(found.flatMap(item => item.missing), 'spread notPersonalField (shared/not-personal-field) on a field that only reads as a name or an address').toEqual([])
    expect(found.flatMap(item => item.wrong), 'a personal field keeps its contact offer').toEqual([])
  })
})
