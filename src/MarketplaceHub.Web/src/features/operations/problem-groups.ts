import { problemState, unsaidModelCode, type Problem } from './problems'

// Sorunlar: the sizes of one product with the same error are one row (owner, 24 Dec 2026: "Tek Satırda Toplansın"). The
// records stay one per size on the server (each is marked and closed on its own); a page of Açık and Görülenler holds each product's sizes whole.

export type ProblemGroup = {
  key: string
  problems: Problem[]
  /** "Tepsi, MZ048, Mavi, 3 beden" and, under it, "L, XL, 2XL". */
  subject: string
  values: string
  noun: 'beden' | 'varyant'
  /** The shared sentence, without the stock code some reasons open with. */
  headline: string
}

const withoutSku = (problem: Problem) => problem.sku ? problem.headline.replace(`'${problem.sku}': `, '').replaceAll(problem.sku, '…') : problem.headline
const sizes = ['3XS', 'XXS', '2XS', 'XS', 'S', 'M', 'L', 'XL', 'XXL', '2XL', '3XL', '4XL', '5XL', '6XL', '7XL', '8XL', '9XL']
const bySize = (left: string, right: string) => sizes.indexOf(left.toUpperCase()) - sizes.indexOf(right.toUpperCase()) || left.localeCompare(right, 'tr', { numeric: true })

function describe(key: string, problems: Problem[]): ProblemGroup {
  const labels = problems.map(problem => problem.variantLabel?.split(' / ') ?? [])
  const same = (at: number) => labels.every(parts => parts.length === labels[0].length && parts[at] === labels[0][at])
  const common = labels[0].filter((_, at) => same(at))
  const own = problems.map((problem, index) => labels[index].filter((_, at) => !same(at)).join(' / ') || problem.sku || '')
  // One differing option is the size; anything else is said as it is.
  const noun = labels.every(parts => parts.length === common.length + 1) ? 'beden' : 'varyant'
  const order = problems.map((_, index) => index).sort((left, right) => bySize(own[left], own[right]))
  return {
    key, noun, headline: withoutSku(problems[0]), problems: order.map(index => problems[index]), values: order.map(index => own[index]).filter(Boolean).join(', '),
    subject: [problems[0].productTitle ?? 'Ürün', unsaidModelCode(problems[0].modelCode, problems[0].productTitle), ...common, `${problems.length.toLocaleString('tr-TR')} ${noun}`].filter(Boolean).join(', ')
  }
}

/** The page's rows in their order: a problem alone, or the sizes of one product with the same error, store and state. */
export function groupProblems(items: readonly Problem[]): Array<Problem | ProblemGroup> {
  const groups = new Map<string, Problem[]>()
  for (const problem of items) {
    const key = problem.productId ? JSON.stringify([problem.connectionId, problem.kind, problem.productId, withoutSku(problem), problem.nextStep, problemState(problem).label]) : problem.id
    groups.set(key, [...groups.get(key) ?? [], problem])
  }
  return [...groups].map(([key, problems]) => problems.length === 1 ? problems[0] : describe(key, problems))
}
