---
type: doc
scope: docs/node-operations
---

# Known gaps

- Legacy `/mcp` is operator-only pending the public connector. `Mcp/McpServerSetup.cs` maps it with the `Operator` policy; member login JWTs and API keys get 403. Its 7 internal tools are unaudited and are not a public surface (flow test: `tests/AZOA.WebAPI.IntegrationTests/Mcp/McpOperatorOnlyTests.cs`).
