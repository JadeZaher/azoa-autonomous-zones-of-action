import { StopRun, type Run, type StopKind } from "../run.ts";
import { ident, ours, say, type Say } from "../nodetext.ts";
import type { Scenario } from "./types.ts";
import { allocate } from "./allocate.ts";
import { commerce } from "./commerce.ts";
import { dexQuote } from "./dex-quote.ts";
import { exchange } from "./exchange.ts";
import { fiatCheckoutIntent } from "./fiat-checkout-intent.ts";
import { holds } from "./holds.ts";
import { members } from "./members.ts";
import { token } from "./token.ts";

export interface SubOutcome { scenario: string; stop?: { kind: StopKind; message: Say } }

/** Runs a scenario body; a soft stop ends only that scenario, a fatal stop rethrows. */
export async function runBody(run: Run, scenario: Scenario): Promise<SubOutcome> {
  run.scenario = scenario.name;
  try {
    await run.ensurePosture(true);
    await scenario.run(run);
    return { scenario: scenario.name };
  } catch (error) {
    if (error instanceof StopRun && !error.fatal) return { scenario: scenario.name, stop: { kind: error.kind, message: error.message as Say } };
    throw error;
  }
}

const STEPS: Scenario[] = [members, token, allocate, exchange, commerce, holds, dexQuote, fiatCheckoutIntent];

// Gates: union of the parts; ordering makes later scenarios reuse earlier members/token. Gated or unavailable parts are
// reported and the day continues; reserve-not-funded, cap, auth and rate-limit stops end the whole day.
// Principal: tenant API key. Uses the run's --count for members (default small) and 1 elsewhere.
export const dayInTheLife: Scenario = {
  name: "day-in-the-life",
  summary: "members -> token -> allocate -> exchange -> commerce -> holds -> dex-quote -> fiat-checkout-intent, small counts",
  principal: "tenant key + on-chain key",
  credentials: ["tenant", "onchain"],
  gates: { kyb: "approved", kyc: "per part", stepUp: "none reachable", funding: "ALGO for on-chain parts", keyScope: "per part" },
  needsGenesis: true,
  routes: STEPS.flatMap((s) => s.routes),
  async run(run) {
    const total = run.count;
    const outcomes: SubOutcome[] = [];
    for (const part of STEPS) {
      run.count = part.name === "members" ? Math.min(total, 2) : 1;
      outcomes.push(await runBody(run, part));
    }
    run.count = total;
    run.scenario = "day-in-the-life";
    for (const outcome of outcomes) if (outcome.stop) run.skip(outcome.scenario, say`${ours(ident(outcome.scenario))}: ${ours(outcome.stop.kind)}: ${ours(outcome.stop.message)}`, "gated");
  },
};

export const scenarios: Scenario[] = [members, token, allocate, exchange, commerce, holds, dexQuote, fiatCheckoutIntent, dayInTheLife];
export const findScenario = (name: string): Scenario | undefined => scenarios.find((s) => s.name === name);
