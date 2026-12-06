# scripts/ci — CI helpers

## §shard-integration-tests — class-level sharding of the integration suite

`shard-integration-tests.mjs` splits `AZOA.WebAPI.IntegrationTests` across the `integration` matrix in `.github/workflows/ci.yml`.
The assembly runs serially (`DisableTestParallelization`, shared SurrealDB, one namespace per class), so wall-clock only drops by adding SurrealDB instances: one per shard job.

- `classes`: parses `dotnet test --list-tests` output into the sorted class set (display name up to `(`, minus the method).
- `filter`: every shard computes the same assignment and emits `(<base filter>)&(FullyQualifiedName~Ns.Class.|...)`. Classes listed in `integration-class-weights.json` are bin-packed longest-first by recorded seconds; classes absent from it (new ones) go to `sha256(name) mod N`, so a new test class is picked up with no list edit.
- `verify` (aggregator job): every shard's TRX must contain exactly its assigned classes, no class may appear in two shards, every discovered class must have run, and no TRX may exist for a shard index >= `INTEGRATION_SHARDS`. It prints test totals and the slowest classes; `SHARD_WEIGHTS_OUT=path` writes a refreshed weights file.
- `INTEGRATION_SHARDS` in ci.yml must equal the matrix length; `verify` fails on a mismatch.
- Refreshing weights: take them from the aggregator's output of a green run, commit the file; nothing breaks if it is stale.
