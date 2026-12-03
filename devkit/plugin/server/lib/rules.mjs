import { readFileSync } from 'node:fs'

const rules = JSON.parse(readFileSync(new URL('../data/rules.json', import.meta.url), 'utf8')).rules
/** Only rules with a message pattern can match server text; run-time rules have none, and `new RegExp(undefined)` would match everything. */
const compiled = rules
  .filter((rule) => typeof rule.pattern === 'string' && rule.pattern !== '')
  .map((rule) => ({ rule, regex: new RegExp(rule.pattern) }))

/** Split a joined server message into the pieces the validators produced. */
function pieces(message) {
  const bare = message.replace(/^[^:]*validation failed:\s*/i, '')
  return [message, ...bare.split(/;\s+|\n/)].map((piece) => piece.trim()).filter(Boolean)
}

/** Map a server message to the rules it breaks: id, sentence and the fix. The caller shows unmatched text as-is. */
export function matchRules(message) {
  const found = new Map()
  for (const piece of pieces(String(message ?? ''))) {
    for (const { rule, regex } of compiled) {
      if (!found.has(rule.id) && regex.test(piece)) {
        found.set(rule.id, { ruleId: rule.id, title: rule.title, sentence: rule.sentence, fix: rule.fix, untrusted_server_text: piece })
      }
    }
  }
  return [...found.values()]
}
