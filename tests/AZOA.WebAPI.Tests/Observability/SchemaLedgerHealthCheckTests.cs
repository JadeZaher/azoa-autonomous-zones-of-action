using AZOA.WebAPI.Observability;
using FluentAssertions;

namespace AZOA.WebAPI.Tests.Observability;

public sealed class SchemaLedgerHealthCheckTests
{
    private static readonly IReadOnlyDictionary<string, string> Expected =
        SchemaLedgerHealthCheck.ExpectedChecksums(SchemaLedgerHealthCheck.LocateSchemaRoot(FindRepositoryRoot())!);

    [Fact]
    public void ExpectedSet_IsWhatTheSchemaJobApplies_BaselineBytesWinOverTheGeneratedGolden()
    {
        Expected.Should().ContainKey("mcp_grant.surql").And.ContainKey("20261205_230000__add_mcp_connector_oidc_fields.surql");
        // The production ledger recorded these bytes; the generated golden now carries the connector fields.
        Expected["oidc_client.surql"].Should().Be("e60e14cec63d199f14a2c07a65b8b286972445d151648fd159b155c723535b98");
    }

    [Fact]
    public void Compare_NamesEveryFileTheCrashedSchemaJobLeftBehind_AndNothingWhenCaughtUp()
    {
        // 2026-12-05: the job at d31c90cc aborted, so the ledger held only what 854d5a7c applied.
        var crashed = Expected
            .Where(pair => !pair.Key.StartsWith("mcp_", StringComparison.Ordinal) && !pair.Key.StartsWith("20261205_", StringComparison.Ordinal))
            .ToDictionary(pair => pair.Key, pair => pair.Value);
        crashed["oidc_pending_request.surql"] = new string('0', 64);

        SchemaLedgerHealthCheck.Compare(Expected, crashed).Should().Equal(
            "20261205_230000__add_mcp_connector_oidc_fields.surql (not applied)",
            "mcp_grant.surql (not applied)",
            "mcp_refresh_token.surql (not applied)",
            "mcp_run_confirmation.surql (not applied)",
            "mcp_tool_audit.surql (not applied)",
            "oidc_pending_request.surql (differs)");

        var caughtUp = Expected.ToDictionary(pair => pair.Key, pair => pair.Value.ToUpperInvariant());
        caughtUp["schema_file_the_build_no_longer_ships.surql"] = "ab";
        SchemaLedgerHealthCheck.Compare(Expected, caughtUp).Should().BeEmpty();
    }

    private static string FindRepositoryRoot()
    {
        for (var directory = new DirectoryInfo(AppContext.BaseDirectory); directory is not null; directory = directory.Parent)
        {
            if (File.Exists(Path.Combine(directory.FullName, "AZOA.WebAPI.csproj")))
                return directory.FullName;
        }
        throw new InvalidOperationException("Repository root not found.");
    }
}
