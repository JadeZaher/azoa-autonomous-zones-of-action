using System.Text.Json;
using System.Security.Cryptography;
using AZOA.WebAPI.Core.Surreal;
using FluentAssertions;
using Microsoft.Extensions.Configuration;

namespace AZOA.WebAPI.Tests.Core;

public sealed class SurrealDeploymentLeastPrivilegeContractTests
{
    // Baseline generation 2 — re-based 2026-09-05 by the D28 terminology sweep
    // (avatar->user, quest->action). These files are normally immutable: they
    // describe what a deployment materializes from, and this test exists to stop
    // anyone editing one by accident. Re-basing was legitimate here only because
    // D31 wipes and re-seeds the live database (it held 6 avatar + 2 api_key rows
    // and nothing else), so no deployed data depends on generation 1. Had any
    // real data existed, the rename would have had to ship as a forward migration
    // and these checksums would have stayed frozen.
    //
    // Generation 1 checksums, retained so the re-base is auditable:
    //   admin_bootstrap_state 89531eaf99831478f07018f63fbd5d8e20d10296283d258f350ad6f8dc7c6483
    //   bridge_tx             eb42fc6b723d7fc91ba95e8bddef58d9c994b07ad89a96d20a291ef55f584084
    //   holon                 befd3f9dd6e9a15a8f6dcc278153d028c1da1629b836bf2f15621424bfd7605e
    //   kyc_submission        aad029ce96cc6009b147b5022d275abb42ae4d0a7011261f6e63a6dc633e7ac2
    //   operation_log         f67cb9da11f239416dabb42ab9839f9615bb782aa586688d6ce95c8da7b8994c
    //   swap_state            40f8f1ba577fbb6511da0432c3a0f2616e8b28e35e0477d7bc69a0808ea2ef99
    [Theory]
    [InlineData("admin_bootstrap_state.surql", "cb3db762b7990670805a50b6179a16cd22492ca12df17701cef4d88b75b473eb")]
    [InlineData("bridge_tx.surql", "8c9da0afb2d9039ee5e48575cb58c54391605a79878d9196cf9cd16414011e19")]
    [InlineData("holon.surql", "2f8e9478702c665a2d24201eefee7dc5d29769d8efe820ebe90478f4e5281291")]
    // kyc_submission re-pinned a second time within the SAME unshipped generation:
    // the rename left "for an user" in a -- Note: comment and the grammar repair
    // fixed it. Comment-only, zero schema effect. Folding it into generation 2
    // rather than declaring a generation 3 is honest because generation 2 has
    // never been applied to any deployment - the D31 wipe is still pending.
    [InlineData("kyc_submission.surql", "fba8793aa7f23506b3e02a502147a86a5e631a8ece759ee472e5d49e6aa7edbe")]
    [InlineData("operation_log.surql", "fff794131ab3b093b7c6c93ce9edfa3b994433992678024f332a2af59c39744f")]
    // user.surql joined the baselined set 2026-10-18 (user-discoverable): the exact pre-change
    // generated golden, before `discoverable` — see CompatibilityBaselines/README.md.
    [InlineData("user.surql", "c29e9122d4888795249030376909e7ab0702d2a138030bca3a5fae468312af87")]
    // Operator-actor audits joined 2026-10-18 (node-admin lane A2): pre-change goldens, see CompatibilityBaselines/README.md.
    [InlineData("kyc_control_audit.surql", "d51c8459601a8afae92b9b6d5ed6c414881ee504100fdbe49f9a28d99f238aa9")]
    [InlineData("node_governance_audit.surql", "b2aa8a48bc44ec1fa86d26c795e7128a34abca7108966282ae00912308fe9cfe")]
    [InlineData("node_fee_audit.surql", "24c2f0854f76d024477b412768ca7cd90ff73e1678095a3cf60e2fc8e85c2913")]
    [InlineData("node_treasury_audit.surql", "ca09cda1ee4c9dca9fd3477a936c719ec7e568c5b671be920dedc65dac69e9da")]
    [InlineData("action_recovery_audit.surql", "2c338a817a619e3b04255c3b23d75a2b0331fdf2bb1027e787f97517e9e632bb")]
    // KYC identity + AML screening joined 2026-11-27 (Didit + provider-neutral screening): pre-change goldens.
    [InlineData("kyc_identity.surql", "3fe81f5ed93668445d8cb9f340c4a979de33b802dea55742fe92c8438fecb835")]
    [InlineData("kyc_screening_result.surql", "5b07165569bdb5344f20a646592beb5a4132b39316d4f28958c50eba52520120")]
    [InlineData("kyc_screening_monitor.surql", "034b97fff1786fe5cc399d72d854dac37fda564559bfa33443919a6a67942171")]
    // OIDC tables joined 2026-12-05 (MCP connector recovery): the bytes the production ledger recorded at 854d5a7c.
    [InlineData("oidc_authorization_code.surql", "19b7c77e24a375e763885004b22e0d0f6f1ec6af4de93ca9b226b581fcc1ff6d")]
    [InlineData("oidc_client.surql", "e60e14cec63d199f14a2c07a65b8b286972445d151648fd159b155c723535b98")]
    [InlineData("oidc_pending_request.surql", "96aeedffce75fec3e959fc5e3bb08c79d7709a5fd04ca6fa44f5f478b9bb1793")]
    public void CompatibilityBaseline_RetainsTheShippedChecksum(string fileName, string expectedChecksum)
    {
        var path = Path.Combine(
            FindRepositoryRoot(),
            "Persistence",
            "SurrealDb",
            "CompatibilityBaselines",
            fileName);

        var checksum = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path)))
            .ToLowerInvariant();

        checksum.Should().Be(expectedChecksum);
    }

    [Fact]
    public void CompatibilityBaselines_KeepForwardMigrationsForCurrentGeneratedSchema()
    {
        var migrations = Path.Combine(FindRepositoryRoot(), "Persistence", "SurrealDb", "Migrations");
        var holon = File.ReadAllText(Path.Combine(
            migrations,
            "20260718_135000__add_holon_transfer_reservation.surql"));
        var confirmation = File.ReadAllText(Path.Combine(
            migrations,
            "20260718_136000__add_pending_confirmation_states.surql"));

        holon.Should().Contain("transfer_reservation_key")
            .And.Contain("transfer_target_user_id")
            .And.Contain("transfer_reserved_at")
            .And.Contain("last_transfer_settlement_key")
            .And.Contain("holon_transfer_reservation")
            .And.NotContain("OVERWRITE");
        confirmation.Should().Contain("DEFINE PARAM OVERWRITE $operation_log_status")
            .And.Contain("DEFINE FIELD OVERWRITE status ON TABLE operation_log")
            .And.NotContain("swap_state", "swap_state was pruned at the round-4 generation reset")
            .And.Contain("PendingConfirmation");
    }

    [Fact]
    public void RailwaySchemaJob_UsesDockerAndSurfacesARepeatedFailure()
    {
        var path = Path.Combine(
            FindRepositoryRoot(),
            "deploy",
            "railway",
            "schema.railway.json");
        using var document = JsonDocument.Parse(File.ReadAllText(path));
        var build = document.RootElement.GetProperty("build");
        var deploy = document.RootElement.GetProperty("deploy");

        build.GetProperty("builder").GetString().Should().Be("DOCKERFILE");
        build.GetProperty("dockerfilePath").GetString().Should().Be("Dockerfile");
        deploy.GetProperty("startCommand").GetString()
            .Should().Be("/usr/local/bin/docker-entrypoint.sh schema");
        deploy.GetProperty("restartPolicyType").GetString().Should().Be("ON_FAILURE");
        deploy.GetProperty("restartPolicyMaxRetries").GetInt32().Should().Be(1);
    }

    [Fact]
    public void ProductionEntrypoint_RequiresExternalMigrationsAndNeverForcesChecksums()
    {
        var entrypoint = File.ReadAllText(Path.Combine(FindRepositoryRoot(), "docker-entrypoint.sh"));

        entrypoint.Should().Contain("Production refuses API-boot migrations")
            .And.Contain("DEFINE USER OVERWRITE")
            .And.Contain("ROLES EDITOR")
            .And.Contain("setpriv --reuid")
            .And.Contain("--no-reconcile")
            .And.NotContain("--force")
            .And.NotContain("--allow-destructive");
    }

    [Fact]
    public void ProductionEntrypoint_AllowsQuotedOwnerPunctuationButKeepsRuntimePasswordUrlSafe()
    {
        var entrypoint = File.ReadAllText(Path.Combine(FindRepositoryRoot(), "docker-entrypoint.sh"));
        var schemaValidation = ShellFunction(entrypoint, "require_schema_job_config");
        var runtimeProvisioning = ShellFunction(entrypoint, "provision_runtime_user");

        ShellFunction(entrypoint, "is_strong_printable_secret")
            .Should().Contain("[ \"${#1}\" -ge 32 ]")
            .And.Contain("*[![:print:]]*");
        schemaValidation.Should()
            .Contain("grep -Eq '^[A-Za-z0-9_][A-Za-z0-9_-]{2,63}$'")
            .And.Contain("is_strong_printable_secret \"$SURREALFORGE_PASS\"")
            .And.NotContain(
                "printf '%s' \"$SURREALFORGE_PASS\" | grep -Eq '^[A-Za-z0-9._~-]{32,}$'");
        runtimeProvisioning.Should().Contain(
            "printf '%s' \"$runtime_user\" | grep -Eq '^[A-Za-z][A-Za-z0-9_]{2,63}$'")
            .And.Contain(
                "printf '%s' \"$runtime_pass\" | grep -Eq '^[A-Za-z0-9._~-]{32,}$'");
    }

    [Fact]
    public void RailwayTemplate_SeparatesSchemaOwnerFromDatabaseScopedRuntimeCredentials()
    {
        var path = Path.Combine(FindRepositoryRoot(), "deploy", "railway", "template.json");
        using var document = JsonDocument.Parse(File.ReadAllText(path));
        var services = document.RootElement.GetProperty("services").EnumerateArray().ToArray();
        var databaseVariables = services.Single(service => service.GetProperty("name").GetString() == "surrealdb")
            .GetProperty("variables");
        var databaseService = services.Single(service => service.GetProperty("name").GetString() == "surrealdb");
        var schemaService = services.Single(service => service.GetProperty("name").GetString() == "azoa-schema");
        var schemaVariables = schemaService.GetProperty("variables");
        var apiService = services.Single(service => service.GetProperty("name").GetString() == "azoa-api");
        var apiVariables = apiService.GetProperty("variables");
        var frontendService = services.Single(service => service.GetProperty("name").GetString() == "azoa-frontend");

        databaseVariables.GetProperty("SURREAL_USER").GetString().Should().Be("azoa_schema_owner");
        databaseVariables.GetProperty("SURREAL_PASS").GetString().Should().Be("${{secret(48)}}");
        databaseVariables.GetProperty("PORT").GetString().Should().Be("8000");
        databaseVariables.GetProperty("RAILWAY_RUN_UID").GetString().Should().Be("0");
        databaseVariables.GetProperty("SURREAL_BIND").GetString().Should().Be("0.0.0.0:8000");
        databaseVariables.GetProperty("SURREAL_PATH").GetString().Should().Be("<SUPPORTED_SURREAL_STORAGE_URI>");
        databaseVariables.TryGetProperty("SURREAL_SYNC_DATA", out _).Should().BeFalse();
        databaseService.GetProperty("source").GetProperty("image").GetString().Should().Be(
            "<SUPPORTED_SURREAL_IMAGE_REFERENCE>");
        databaseService.GetProperty("deploy").GetProperty("startCommand").GetString()
            .Should().Be("/surreal start");
        schemaVariables.GetProperty("SURREALFORGE_USER").GetString()
            .Should().Be("${{surrealdb.SURREAL_USER}}");
        schemaVariables.GetProperty("SURREALFORGE_PASS").GetString()
            .Should().Be("${{surrealdb.SURREAL_PASS}}");
        schemaVariables.GetProperty("AZOA_RUNTIME_USER").GetString().Should().Be("azoa_runtime");
        schemaVariables.GetProperty("AZOA_RUNTIME_PASSWORD").GetString().Should().Be("${{secret(48)}}");
        apiVariables.GetProperty("SurrealRuntime__User").GetString()
            .Should().Be("${{azoa-schema.AZOA_RUNTIME_USER}}");
        apiVariables.GetProperty("SurrealRuntime__Password").GetString()
            .Should().Be("${{azoa-schema.AZOA_RUNTIME_PASSWORD}}");
        apiVariables.GetProperty("SurrealRuntime__AuthenticationScope").GetString()
            .Should().Be("Database");
        apiVariables.GetProperty("Blockchain__Bridge__RealValueEnabled").GetString()
            .Should().Be("false");
        apiVariables.GetProperty("NodeOperator__Username").GetString().Should().Be("node-operator");
        apiVariables.GetProperty("NodeOperator__Password").GetString().Should().Be("${{secret(48)}}");
        apiVariables.GetProperty("NodeOperator__CredentialRevision").GetString().Should().Be("1");
        apiVariables.GetProperty("NodeOperator__SessionMinutes").GetString().Should().Be("20");
        apiVariables.GetProperty("Kyc__Provider").GetString().Should().Be("unavailable");
        apiVariables.GetProperty("Kyc__ApprovalPolicy__AllowManualInDevelopment").GetString().Should().Be("false");
        apiVariables.GetProperty("Kyc__VeriffApiKey").GetString().Should().BeEmpty();
        apiVariables.GetProperty("Kyc__Hosted__ApiKey").GetString().Should().BeEmpty();
        apiVariables.GetProperty("Kyc__Hosted__WebhookSecret").GetString().Should().BeEmpty();
        apiVariables.GetProperty("Kyc__Hosted__BaseUrl").GetString().Should().BeEmpty();
        apiVariables.TryGetProperty("AUTOMAPPER_LICENSE_KEY", out _).Should().BeFalse();
        apiVariables.GetProperty("RAILWAY_RUN_UID").GetString().Should().Be("0");
        schemaService.GetProperty("source").GetProperty("image").GetString()
            .Should().Be(apiService.GetProperty("source").GetProperty("image").GetString());
        schemaService.GetProperty("deploy").GetProperty("startCommand").GetString()
            .Should().Be("/usr/local/bin/docker-entrypoint.sh schema");
        schemaService.GetProperty("deploy").GetProperty("restartPolicyType").GetString()
            .Should().Be("ON_FAILURE");
        schemaService.GetProperty("deploy").GetProperty("restartPolicyMaxRetries").GetInt32()
            .Should().Be(1);
        frontendService.GetProperty("source").GetProperty("image").GetString()
            .Should().Be("<PROMOTED_FRONTEND_IMAGE_REFERENCE>");

        var resolvedProductionConfig = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["SurrealRuntime:Endpoint"] = "http://surrealdb.internal:8000",
                ["SurrealRuntime:Namespace"] = apiVariables.GetProperty("SurrealRuntime__Namespace").GetString(),
                ["SurrealRuntime:Database"] = apiVariables.GetProperty("SurrealRuntime__Database").GetString(),
                ["SurrealRuntime:User"] = "generated-runtime-user",
                ["SurrealRuntime:Password"] = "generated-runtime-password",
                ["SurrealRuntime:AuthenticationScope"] = apiVariables
                    .GetProperty("SurrealRuntime__AuthenticationScope").GetString(),
                ["AZOA_SKIP_MIGRATIONS"] = apiVariables.GetProperty("AZOA_SKIP_MIGRATIONS").GetString()
            })
            .Build();

        var guard = () => SurrealRuntimeConfigurationGuard.GuardProduction(
            resolvedProductionConfig, isProduction: true);
        guard.Should().NotThrow();

        var template = File.ReadAllText(path);
        template.Should().Contain("<PROMOTED_API_IMAGE_REFERENCE>")
            .And.Contain("<PROMOTED_FRONTEND_IMAGE_REFERENCE>")
            .And.NotContain("\"branch\"")
            .And.NotContain("SurrealDb__User")
            .And.NotContain("SurrealDb__Password");
    }

    private static string FindRepositoryRoot()
    {
        for (var directory = new DirectoryInfo(AppContext.BaseDirectory);
             directory is not null;
             directory = directory.Parent)
        {
            if (File.Exists(Path.Combine(directory.FullName, "AZOA.WebAPI.csproj")))
                return directory.FullName;
        }

        throw new DirectoryNotFoundException("Could not locate the AZOA repository root.");
    }

    private static string ShellFunction(string script, string name)
    {
        script = script.ReplaceLineEndings("\n");
        var start = script.IndexOf($"{name}() {{", StringComparison.Ordinal);
        start.Should().BeGreaterThanOrEqualTo(0);
        var end = script.IndexOf("\n}\n", start, StringComparison.Ordinal);
        end.Should().BeGreaterThan(start);
        return script[start..(end + 3)];
    }
}
