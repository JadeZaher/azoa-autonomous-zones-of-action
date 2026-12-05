import { appendFileSync } from "node:fs";
import { Ledger } from "../src/ledger.ts";

// Child process for the cross-process lock test: hammers the shared ledger, journalling every critical section.
const [path, tag, journal] = process.argv.slice(2) as [string, string, string];
const ledger = new Ledger(path, "ns");
const limits = { perHour: 40, perDay: 1000, amountPerHour: 10_000n, amountPerDay: 10_000n };
const spin = (ms: number) => { const until = Date.now() + ms; while (Date.now() < until); };
let reserved = 0;
for (let i = 0; i < 40; i++) {
  // The invariant under test: between "enter" and "exit" no other process is inside a critical section.
  ledger.mutate(() => { appendFileSync(journal, `${tag} enter\n`); spin(tag === "a" && i === 5 ? 700 : 1); appendFileSync(journal, `${tag} exit\n`); });
  if (ledger.tryReserve(tag, 1n, limits) === undefined) reserved++;
}
const claim = ledger.claimToken(tag);
process.stdout.write(JSON.stringify({ reserved, claim }));
