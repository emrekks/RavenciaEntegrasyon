// Texts of the bulk return approval: the question asked before the decisions are sent and the failure report after.

export type BulkApproveScope = { platformCode: string; orderNumber: string; units: number }

/** Distinct orders (per marketplace) and the product units the selected returns approve. */
export function bulkApproveCounts(items: readonly BulkApproveScope[]): { orders: number; units: number } {
  const orders = new Set(items.map(item => `${item.platformCode.toUpperCase()}:${item.orderNumber.trim()}`))
  const units = items.reduce((sum, item) => sum + Math.max(0, item.units), 0)
  return { orders: orders.size, units }
}

/** "2 sipariş ve 3 ürün onaylanacak. Onaylamak istiyor musunuz?" */
export function bulkApproveConfirmText(items: readonly BulkApproveScope[]): string {
  const { orders, units } = bulkApproveCounts(items)
  return `${orders.toLocaleString('tr-TR')} sipariş ve ${units.toLocaleString('tr-TR')} ürün onaylanacak. Onaylamak istiyor musunuz?`
}

/**
 * Names the orders whose approval failed, so the toast says which ones to look at after the popups close. A reason
 * shared by every failure is added once; differing reasons stay in the notification's per-order details.
 */
export function bulkApproveFailureText(failures: ReadonlyArray<{ orderNumber: string; message: string }>): string {
  if (failures.length === 0) return ''
  const orders = Array.from(new Set(failures.map(failure => failure.orderNumber))).join(', ')
  const reasons = new Set(failures.map(failure => failure.message.trim()).filter(Boolean))
  const reason = reasons.size === 1 ? ` Neden: ${[...reasons][0]!.replace(/[.\s]+$/u, '')}.` : ''
  return `Onaylanamayan ${failures.length === 1 ? 'sipariş' : 'siparişler'}: ${orders}.${reason}`
}

/**
 * How many decisions of one store go out at once (owner, 1 Dec 2026: "İadeleri çok yavaş onaylıyor"). Each is a write
 * on the marketplace with its own idempotency key; the server's shared quota still holds what the marketplace allows
 * (Trendyol claim approve/reject 5 a minute), so this only stops one store's returns from queueing behind each other
 * and behind another store's. Different stores run side by side.
 */
export const bulkDecisionParallelPerStore = 3

/**
 * Runs task once for every item: up to `perGroup` at a time within a group (the store), every group side by side.
 * One failure never stops the others (task reports its own outcome); onEach sees every outcome as it arrives.
 */
export async function runBoundedByGroup<T, R>(items: readonly T[], groupOf: (item: T) => string, perGroup: number, task: (item: T) => Promise<R>, onEach?: (item: T, result: R) => void): Promise<Map<T, R>> {
  const results = new Map<T, R>()
  const groups = new Map<string, T[]>()
  for (const item of items) groups.set(groupOf(item), [...(groups.get(groupOf(item)) ?? []), item])
  await Promise.all(Array.from(groups.values(), async group => {
    const queue = [...group]
    const worker = async () => {
      for (let item = queue.shift(); item !== undefined; item = queue.shift()) {
        const result = await task(item)
        results.set(item, result)
        onEach?.(item, result)
      }
    }
    await Promise.all(Array.from({ length: Math.max(1, Math.min(perGroup, group.length)) }, worker))
  }))
  return results
}

// One bulk decision sends one request per return, each a write on the marketplace. The selection
// follows the page size (up to 200); a decision is capped so a single click never sends hundreds of writes.
export const bulkDecisionLimit = 50

/** Why the bulk decision buttons are off for this many selected returns; null while the count is within the cap. */
export function bulkDecisionLimitText(selected: number): string | null {
  return selected > bulkDecisionLimit ? `Toplu kararda en çok ${bulkDecisionLimit} iade seçilebilir; ${selected - bulkDecisionLimit} iadenin seçimini kaldırın.` : null
}
