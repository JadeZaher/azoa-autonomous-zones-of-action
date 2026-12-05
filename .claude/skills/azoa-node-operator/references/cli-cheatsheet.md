# azoa-node CLI cheat sheet (verified against tools/azoa-node-cli/README.md and src/cli.ts)

Global flags: `--profile <name>`, `--json` (one JSON object on stdout; errors on stderr). Exit codes: 0 ok, 2 usage/not found/conflict, 3 auth
(`AUTH_FAILED`, `STEP_UP_REQUIRED`, `ADMIN_LOCKED`), 4 permission, 5 network/server/rate limit, 6 audit integrity alert.

| Task | Command |
|---|---|
| Add a profile | `azoa-node profile add <name> --origin https://api.azoa.ardanova.com --kind admin --key-name <key> --use` |
| Log in / out / who am I | `azoa-node login`, `azoa-node logout`, `azoa-node whoami` |
| Audit | `azoa-node audit tail --limit 50`, `azoa-node audit verify`, `azoa-node audit verify --full` |
| Invitations | `azoa-node invite create --kind dapp-builder --unverified --display-name "zz-x" --expires-in-hours 24 --note "reason"`; `invite list --status pending`; `invite revoke <id>` |
| Admins (owner) | `admins list|show|create|suspend|reactivate|revoke|activate|roles|revoke-sessions`; `operator create --role custody-operator` |
| Sessions | `sessions list`, `sessions revoke <handle>` |
| Passthrough (reads only for AI; never for writes) | `azoa-node api GET /api/operator/custody/status` |

Rules: never pass a passphrase or enrollment token as an argument (prompt or stdin; `AZOA_KEY_PASSPHRASE` for passphrases). In Git Bash set `MSYS_NO_PATHCONV=1` for `/api/...` paths.
Key and config state is in `~/.azoa/` (keys mode 600). Do not read key files.
