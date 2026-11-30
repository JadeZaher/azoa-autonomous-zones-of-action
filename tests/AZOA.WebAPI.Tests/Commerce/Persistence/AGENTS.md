# Commerce persistence tests

Real SurrealDB, nothing mocked: `CommerceSurrealFixture` creates one namespace, applies the committed `Generated/Schemas/*.surql` of every commerce table (the bytes the deploy applies), and runs statements over HTTP `/sql`.

- Each uniqueness rule: the conflicting second row is refused, the first row is byte-identical afterwards, a row differing in the key part is accepted. Deleting an index or assert from the golden turns these red (checked by stripping `UNIQUE` and the money assert).
- Endpoint: `AZOA_TEST_SURREAL_ENDPOINT` or `http://127.0.0.1:8020` (the CI port). `[RealSurrealFact]` skips when unreachable unless `AZOA_REQUIRE_REAL_SURREAL=1`, which turns an unreachable server into a failure.
- Why here and not in `AZOA.WebAPI.IntegrationTests`: the slice owns only this directory. CI starts SurrealDB for the integration project only, so the unit job skips these; the join slice should either run this project with `AZOA_REQUIRE_REAL_SURREAL=1` after the SurrealDB service is up, or move the directory (it has no dependencies on the rest of the test project).
