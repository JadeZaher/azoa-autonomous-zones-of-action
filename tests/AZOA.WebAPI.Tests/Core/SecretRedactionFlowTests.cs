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

    [Theory]
    [InlineData("task_test_retry")]
    [InlineData("risk_live_limits")]
    [InlineData("network_test_x")]
    [InlineData("disk_test_quota_exceeded")]
    [InlineData("desk_live_queue and flask_test_1")]
    [InlineData("whsecret_is_not_a_prefix_match")]
    public void SecretRedaction_OrdinaryWordsThatEndInKeyPrefixLettersSurviveUntouched(string text)
    {
        RedactionFilter.RedactSecretValues(text).Should().Be(text);
        RedactionFilter.RedactJson($"{{\"note\":\"{text}\"}}", []).Should().Be($"{{\"note\":\"{text}\"}}");
    }

    [Theory]
    [InlineData("{0}", "[REDACTED]")]
    [InlineData("key {0} end", "key [REDACTED] end")]
    [InlineData("key={0}", "key=[REDACTED]")]
    [InlineData("key:{0}", "key:[REDACTED]")]
    [InlineData("\"{0}\"", "\"[REDACTED]\"")]
    [InlineData("/v1/{0}/charge", "/v1/[REDACTED]/charge")]
    [InlineData("{{\"auth\":\"{0}\",\"id\":\"task_test_retry\"}}", "{\"auth\":\"[REDACTED]\",\"id\":\"task_test_retry\"}")]
    public void SecretRedaction_RealKeyShapesAreRedactedAtEveryBoundary(string template, string expected)
    {
        RedactionFilter.RedactSecretValues(string.Format(template, Sentinel)).Should().Be(expected);
        RedactionFilter.RedactSecretValues(string.Format(template, "whsec_" + "SENTINEL51abc")).Should().Be(expected);
        RedactionFilter.RedactJson(string.Format(template, Sentinel), []).Should().Be(expected);
    }

    [Fact]
    public async Task SecretRedaction_StripeKeyInRequestScopeValues_NeverReachesJsonl()
    {
        var directory = CreateTempDirectory();
        try
        {
            var options = new JsonlExceptionLoggerOptions { Enabled = true, Directory = directory };
            using var writer = new JsonlExceptionWriter(options);
            await writer.StartAsync(CancellationToken.None);
            var scopes = new LoggerExternalScopeProvider();
            var logger = new JsonlExceptionLogger("AZOA.WebAPI.Tests", writer, options, scopes);

            using (scopes.Push(new Dictionary<string, object?> { ["requestPath"] = $"/hooks/{Sentinel}/task_test_retry", ["requestId"] = "req-1" }))
                logger.Log(LogLevel.Error, new EventId(8), "boom", new InvalidOperationException("x"), (state, _) => state);
            await writer.StopAsync(CancellationToken.None);

            var raw = File.ReadAllText(Directory.GetFiles(directory, "*.jsonl").Single());
            raw.Should().NotContain(Sentinel);
            using var document = JsonDocument.Parse(raw.Trim());
            document.RootElement.GetProperty("requestPath").GetString().Should().Be("/hooks/[REDACTED]/task_test_retry");
            document.RootElement.GetProperty("requestId").GetString().Should().Be("req-1");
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
