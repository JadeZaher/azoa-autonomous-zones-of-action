import { Ledger } from "../src/ledger.ts";

// Child process for the cross-process lock test: hammers the shared ledger and reports what it won.
const [path, tag] = process.argv.slice(2) as [string, string];
const ledger = new Ledger(path, "ns");
const limits = { perHour: 40, perDay: 1000, amountPerHour: 10_000n, amountPerDay: 10_000n };
let reserved = 0;
for (let i = 0; i < 30; i++) if (ledger.tryReserve(tag, 1n, limits) === undefined) reserved++;
const claim = ledger.claimToken(tag);
process.stdout.write(JSON.stringify({ reserved, claim }));
