/** Process-wide FIFO lock: mutating tool calls run one at a time so caps and the ledger stay exact. */
let tail: Promise<unknown> = Promise.resolve();
export function exclusive<T>(work: () => Promise<T>): Promise<T> {
  const result = tail.then(work, work);
  tail = result.catch(() => undefined);
  return result;
}
