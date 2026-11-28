using AZOA.WebAPI.Core.Diagnostics;
using FluentAssertions;
using Microsoft.Extensions.Logging;
using System.Text.Json;

namespace AZOA.WebAPI.Tests.Core;

public sealed class SecretRedactionFlowTests
{
    // Assembled at runtime so the repo never contains a literal that secret scanners flag.
    private static readonly string Sentinel = "rk_" + "test_SENTINEL51abc";

    [Fact]
    public async Task SecretRedaction_StripeKeyInMessageStatementAndParams_NeverReachesJsonl()
    {
        var directory = CreateTempDirectory();
        try
        {
            var options = new JsonlExceptionLoggerOptions { Enabled = true, Directory = directory };
            using var writer = new JsonlExceptionWriter(options);
            await writer.StartAsync(CancellationToken.None);
            var logger = new JsonlExceptionLogger("AZOA.WebAPI.Tests", writer, options, new LoggerExternalScopeProvider());

            var fault = new InvalidOperationException($"Payout refused by gateway using {Sentinel} for merchant.",
                new HttpRequestException($"Upstream rejected {Sentinel}"));
            fault.Data["SurrealStatement"] = $"UPDATE payout SET note = $note WHERE id = $id; -- key {Sentinel}";
            fault.Data["SurrealParams"] = new Dictionary<string, object?>
            {
                ["id"] = "payout-42",
                ["note"] = $"charged with {Sentinel} today",
                ["stripe_key"] = Sentinel,
            };
            logger.Log(LogLevel.Critical, new EventId(7), $"Payout failed for {Sentinel}.", fault, (state, _) => state);
            await writer.StopAsync(CancellationToken.None);

            var raw = File.ReadAllText(Directory.GetFiles(directory, "*.jsonl").Single());
            raw.Should().NotContain(Sentinel);

            using var document = JsonDocument.Parse(raw.Trim());
            var root = document.RootElement;
            root.GetProperty("message").GetString().Should().Be("Payout failed for [REDACTED].");
            root.GetProperty("exceptionMessage").GetString()
                .Should().Be("Payout refused by gateway using [REDACTED] for merchant.");
            root.GetProperty("innerChain")[0].GetString()
                .Should().Contain("Upstream rejected [REDACTED]");
            root.GetProperty("surrealStatement").GetString()
                .Should().Be("UPDATE payout SET note = $note WHERE id = $id; -- key [REDACTED]");

            var loggedParameters = root.GetProperty("surrealParams");
            loggedParameters.GetProperty("id").GetString().Should().Be("payout-42", "non-secret parameters stay readable");
            loggedParameters.GetProperty("note").GetString().Should().Be("charged with [REDACTED] today");
            loggedParameters.GetProperty("stripe_key").GetString().Should().Be("[REDACTED]");
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    private static string CreateTempDirectory()
    {
        var path = Path.Combine(Path.GetTempPath(), $"azoa-secret-redaction-{Guid.NewGuid():N}");
        Directory.CreateDirectory(path);
        return path;
    }
}
