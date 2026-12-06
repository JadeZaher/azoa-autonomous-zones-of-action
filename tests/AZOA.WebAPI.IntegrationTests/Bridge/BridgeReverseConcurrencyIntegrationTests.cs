using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using FluentAssertions;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using AZOA.WebAPI.Core;
using AZOA.WebAPI.Interfaces;
using AZOA.WebAPI.Interfaces.Stores;
using AZOA.WebAPI.Core.Blockchain.Wormhole;
using AZOA.WebAPI.IntegrationTests.Factories;
using AZOA.WebAPI.Models;
using AZOA.WebAPI.Models.Bridge;
using AZOA.WebAPI.Models.Responses;
using AZOA.WebAPI.Providers.Blockchain;
using AZOA.WebAPI.Providers.Stores.Surreal;

namespace AZOA.WebAPI.IntegrationTests.Bridge;

/// <summary>
/// N concurrent POST /api/bridge/{id}/reverse against the REAL SurrealDB store on a simulated route:
/// the unique-key idempotency claim and the conditional Completed→Reversing transition must elect
/// exactly one burn. The burn is observed on the simulated chain ledger (one burn = one debit).
/// </summary>
[Trait("Category", "BridgeSafetyHardening")]
public sealed class BridgeReverseConcurrencyIntegrationTests : IntegrationTestBase
{
    private const string RefundAddress = "refund_addr_brc_0123456789";
    private readonly JsonSerializerOptions _jsonOpts = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter() }
    };

    public BridgeReverseConcurrencyIntegrationTests(AZOATestWebApplicationFactory factory) : base(factory) { }

    [SkippableFact]
    public async Task ConcurrentReverse_SameCompletedBridge_ExactlyOneBurnAndOneRefundedRow()
    {
        Skip.IfNot(await SkipIfSurrealDbUnavailableAsync(),
            "SurrealDB test container not reachable — start it via `pwsh scripts/surrealdb/start-test-container.ps1`.");

        var testNs = TestNamespace;
        await using var derivedFactory = Factory.WithWebHostBuilder(builder =>
        {
            builder.ConfigureAppConfiguration((_, cfg) =>
            {
                cfg.AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["SurrealDb:Namespace"]                = testNs,
                    ["SurrealDb:Database"]                 = "test",
                    ["RateLimiting:Enabled"]               = "false",
                    ["Blockchain:Mode"]                    = "Simulated",
                    ["Blockchain:DefaultChain"]            = "Simulated",
                    ["AZOA:DebugErrors"]                   = "true",
                    ["RateLimiting:Global:PermitLimit"]    = "1000",
                    ["RateLimiting:Financial:PermitLimit"] = "1000",
                });
            });
        });

        var client = derivedFactory.CreateClient();
        client.DefaultRequestHeaders.Add(TestAuthHandler.AuthHeaderName, "true");
        var userId = Guid.Parse(TestAuthHandler.DefaultUserId);

        var executor = await CreateExecutorAsync(testNs);
        var bridgeStore = new SurrealBridgeStore(executor);

        // The reversal may only release to a wallet the bridge owner holds on the source chain.
        using (var scope = derivedFactory.Services.CreateScope())
        {
            var wallet = await scope.ServiceProvider.GetRequiredService<IWalletStore>().UpsertAsync(new Wallet
            {
                UserId = userId, ChainType = "Solana", Address = RefundAddress, WalletType = WalletType.Platform,
            });
            wallet.IsError.Should().BeFalse(wallet.Message);
        }

        var providers = derivedFactory.Services.GetRequiredService<IBlockchainProviderFactory>();
        var chain = providers.GetProvider("Algorand", providers.DefaultNetwork);

        async Task<string> SeedCompletedBridgeAsync(string wrappedToken)
        {
            var id = $"brc_{Guid.NewGuid():N}";
            await bridgeStore.AddBridgeAsync(new BridgeTransactionResult
            {
                Id = id, UserId = userId,
                SourceChain = "Solana", TargetChain = "Algorand",
                SourceTokenId = "token_brc", TargetTokenId = wrappedToken,
                SourceAddress = "source_brc", TargetAddress = $"target_{wrappedToken}",
                Amount = 1, Mode = BridgeMode.Trusted,
                Status = BridgeStatus.Completed, MintTxHash = "prior-mint",
                CreatedAt = DateTime.UtcNow.AddMinutes(-30), CompletedAt = DateTime.UtcNow.AddMinutes(-25),
                IdempotencyKey = $"idem_{id}",
            });
            return id;
        }

        async Task<HttpResponseMessage> ReverseAsync(string id)
        {
            var request = new HttpRequestMessage(HttpMethod.Post, $"/api/bridge/{id}/reverse")
            {
                Content = JsonContent.Create(new { sourceRecipientAddress = RefundAddress }),
            };
            request.Headers.Add(TestAuthHandler.AuthHeaderName, "true");
            return await client.SendAsync(request);
        }

        async Task<long> BurnDebitAsync(string wrappedToken)
        {
            var balance = await chain.GetBalanceAsync($"target_{wrappedToken}", wrappedToken);
            return -long.Parse(balance.Result!);
        }

        // Calibration: one sequential reversal defines what a single burn debits on the simulated ledger.
        var calibrationToken = $"wrapped_cal_{Guid.NewGuid():N}";
        var calibrationId = await SeedCompletedBridgeAsync(calibrationToken);
        using (var calibration = await ReverseAsync(calibrationId))
            calibration.StatusCode.Should().Be(HttpStatusCode.OK, await calibration.Content.ReadAsStringAsync());
        var singleBurnDebit = await BurnDebitAsync(calibrationToken);
        singleBurnDebit.Should().BeGreaterThan(0, "a reversal burns the wrapped asset on the target chain");

        // The race: N concurrent reversals of one bridge.
        var wrappedToken = $"wrapped_race_{Guid.NewGuid():N}";
        var bridgeId = await SeedCompletedBridgeAsync(wrappedToken);
        const int concurrency = 8;
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var tasks = Enumerable.Range(0, concurrency).Select(_ => Task.Run(async () =>
        {
            await gate.Task;
            return await ReverseAsync(bridgeId);
        })).ToList();
        gate.SetResult();
        var responses = await Task.WhenAll(tasks);

        try
        {
            var summary = string.Join(" | ", responses.Take(4).Select(r => $"{(int)r.StatusCode}"));
            (await BurnDebitAsync(wrappedToken)).Should().Be(singleBurnDebit,
                $"exactly one burn must reach the chain; statuses={summary}");

            var finalBridge = await bridgeStore.GetBridgeAsync(bridgeId);
            finalBridge!.Status.Should().Be(BridgeStatus.Refunded, "one terminal record");
            finalBridge.RedemptionTxHash.Should().NotBeNullOrWhiteSpace("the single burn handle is persisted");

            var successes = responses.Where(r => r.IsSuccessStatusCode).ToList();
            successes.Should().NotBeEmpty("the burn owner succeeds");
            foreach (var success in successes)
            {
                var body = await success.Content.ReadFromJsonAsync<BridgeTransactionResult>(_jsonOpts);
                body!.Status.Should().Be(BridgeStatus.Refunded);
                body.RedemptionTxHash.Should().Be(finalBridge.RedemptionTxHash, "a replay must reference the one burn");
            }
            responses.Where(r => !r.IsSuccessStatusCode)
                .Should().OnlyContain(r => r.StatusCode == HttpStatusCode.BadRequest,
                    "losers are refused, never a 5xx");
        }
        finally
        {
            foreach (var r in responses) r.Dispose();
        }
    }
}
