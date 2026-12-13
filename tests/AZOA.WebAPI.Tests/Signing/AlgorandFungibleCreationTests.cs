using System.Net;
using System.Text.Json;
using Algorand.Algod.Model.Transactions;
using Algorand.Utils;
using AZOA.WebAPI.Core;
using AZOA.WebAPI.Helpers;
using AZOA.WebAPI.Interfaces;
using AZOA.WebAPI.Interfaces.Managers;
using AZOA.WebAPI.Interfaces.Stores;
using AZOA.WebAPI.Models.Blockchain;
using AZOA.WebAPI.Models.Responses;
using AZOA.WebAPI.Persistence.SurrealDb.Models;
using AZOA.WebAPI.Providers.Blockchain.Algorand;
using AZOA.WebAPI.Services.Signing;
using FluentAssertions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using AZOA.WebAPI.Core.Signing;
using AlgoAccount = Algorand.Algod.Model.Account;

namespace AZOA.WebAPI.Tests.Signing;

public sealed class AlgorandFungibleCreationTests
{
    [Theory]
    [InlineData("18446744073709551615", true)]
    [InlineData("18446744073709551616", false)]
    [InlineData("01", false)]
    [InlineData("0", false)]
    public async Task QuotePreservesSupplyAndHasNoCustodyOrSubmission(string supply, bool accepted)
    {
        using var f = new Fixture();
        var quote = await f.Provider.QuoteFungibleCreationAsync(f.Intent() with { TotalBaseUnits = supply });
        quote.IsError.Should().Be(!accepted);
        if (accepted) { quote.Result!.NetworkFeeBaseUnits.Should().Be("1000"); quote.Result.MinimumBalanceBaseUnits.Should().Be("100000"); }
        f.Signatures.Should().Be(0);
        f.Rpc.Submissions.Should().BeEmpty();
        f.Store.Rows.Should().BeEmpty();
    }

    [Fact]
    public async Task PreviouslyAdmittedQuoteCanPrepareAfterExpiryWithOriginalBudget()
    {
        using var f = new Fixture();
        var intent = await f.Quoted();
        var quote = intent.Quote! with { ExpiresAt = DateTimeOffset.UtcNow.AddMinutes(-1), QuoteId = "" };
        intent = intent with { Quote = quote with { QuoteId = FungibleCreationIdentity.QuoteId(quote) } };
        var result = await f.Provider.PrepareFungibleCreationAsync(intent);
        result.IsError.Should().BeFalse(result.Message);
        result.Result!.Intent.Quote.Should().Be(intent.Quote);
    }

    [Fact]
    public async Task MissingDirectScopeAndNoncanonicalMetadataRefuseBeforeCustody()
    {
        using var f = new Fixture();
        var intent = f.Intent();
        (await f.Provider.QuoteFungibleCreationAsync(intent with { SigningContext = intent.SigningContext with { Scope = null } })).IsError.Should().BeTrue();
        (await f.Provider.QuoteFungibleCreationAsync(intent with { MetadataHashBase64 = " " + Convert.ToBase64String(new byte[32]) })).IsError.Should().BeTrue();
        f.Signatures.Should().Be(0);
        f.Store.Rows.Should().BeEmpty();
    }

    [Fact]
    public async Task PreparedRecoveryReusesExactBytesAfterRoundsChangeWithoutSubmitting()
    {
        using var f = new Fixture();
        var intent = await f.Quoted();
        var first = await f.Provider.PrepareFungibleCreationAsync(intent);
        first.IsError.Should().BeFalse(first.Message);
        first.Result!.ValidUntilPosition.Should().Be("1100", "the replay-key dedupe bounds a prior attempt by its LastValid");
        f.Rpc.Round += 50;
        var second = await f.Provider.PrepareFungibleCreationAsync(intent);
        second.Result.Should().Be(first.Result);
        f.Signatures.Should().Be(1);
        f.Store.Rows.Should().HaveCount(1);
        f.Rpc.Submissions.Should().BeEmpty();
    }

    [Fact]
    public async Task OverlappingPreparersUseOneWinningPlanDespiteDifferentSuggestedRounds()
    {
        using var f = new Fixture();
        f.HoldFirstSignature = true;
        var intent = await f.Quoted();
        var first = f.Provider.PrepareFungibleCreationAsync(intent);
        try
        {
            await f.FirstSignatureEntered.Task.WaitAsync(TimeSpan.FromSeconds(10));
            f.Rpc.Round += 50;
            var second = await f.Provider.PrepareFungibleCreationAsync(intent);
            f.ReleaseFirstSignature.TrySetResult();
            var original = await first.WaitAsync(TimeSpan.FromSeconds(10));
            original.Result.Should().Be(second.Result);
            f.Store.Rows.Should().ContainSingle();
            f.Rpc.Submissions.Should().BeEmpty();
        }
        finally { f.ReleaseFirstSignature.TrySetResult(); }
    }

    [Fact]
    public async Task LostSendResponseRecoversFinalAssetFromExactReceiptAndRebroadcastsSameWire()
    {
        using var f = new Fixture();
        var prepared = (await f.Provider.PrepareFungibleCreationAsync(await f.Quoted())).Result!;
        f.Rpc.LoseResponse = true;
        await FluentActions.Awaiting(() => f.Provider.SubmitFungibleCreationAsync(prepared)).Should().ThrowAsync<HttpRequestException>();
        var final = await f.Provider.ObserveFungibleCreationAsync(prepared);
        final.IsError.Should().BeFalse(final.Message);
        final.Result!.Verdict.Should().Be("Confirmed");
        final.Result.AssetId.Should().Be("18446744073709551615");
        final.Result.AssetId.Should().NotBe(prepared.TransactionId);
        f.Rpc.LoseResponse = false;
        await f.Provider.SubmitFungibleCreationAsync(prepared);
        f.Rpc.Submissions.Should().HaveCount(2);
        f.Rpc.Submissions[0].Should().Equal(f.Rpc.Submissions[1]);
        f.Signatures.Should().Be(1);
    }

    [Fact]
    public async Task PendingNeverReturnsAnAssetAndPartialHistoryNeverAuthorizesReplacement()
    {
        using var f = new Fixture();
        var prepared = (await f.Provider.PrepareFungibleCreationAsync(await f.Quoted())).Result!;
        var pending = await f.Provider.ObserveFungibleCreationAsync(prepared);
        pending.Result!.Verdict.Should().Be("Pending");
        pending.Result.AssetId.Should().BeNull();
        f.Rpc.Round = 10000;
        f.Rpc.Continuation = "more-history";
        (await f.Provider.ObserveFungibleCreationAsync(prepared)).Result!.Verdict.Should().Be("NeedsOperator");
        f.Rpc.Continuation = null;
        (await f.Provider.ObserveFungibleCreationAsync(prepared)).Result!.Verdict.Should().Be("ExpiredAbsent");
    }

    [Theory]
    [InlineData("total")]
    [InlineData("creator")]
    [InlineData("fee")]
    [InlineData("malformed-fee")]
    public async Task WrongReceiptSemanticsCannotComplete(string tamper)
    {
        using var f = new Fixture();
        var prepared = (await f.Provider.PrepareFungibleCreationAsync(await f.Quoted())).Result!;
        await f.Provider.SubmitFungibleCreationAsync(prepared);
        f.Rpc.Tamper = tamper;
        var result = await f.Provider.ObserveFungibleCreationAsync(prepared);
        result.IsError.Should().BeTrue();
        result.Result.Should().BeNull();
    }

    [Fact]
    public async Task WrongCustodyKeyAndTrailingEnvelopeCannotBecomeASavedCandidate()
    {
        using var f = new Fixture();
        var intent = await f.Quoted();
        f.WrongSigningKey = true;
        await FluentActions.Awaiting(() => f.Provider.PrepareFungibleCreationAsync(intent)).Should().ThrowAsync<InvalidOperationException>();
        f.Store.Rows.Values.Single().PreparedJson.Should().BeNull();
        f.WrongSigningKey = false;
        var prepared = (await f.Provider.PrepareFungibleCreationAsync(intent)).Result!;
        var wire = Convert.FromBase64String(prepared.SignedTransactionBase64);
        var appended = prepared with { SignedTransactionBase64 = Convert.ToBase64String(wire.Concat(wire).ToArray()) };
        f.Store.Rows[prepared.PreparationId].PreparedJson = JsonSerializer.Serialize(appended);
        await FluentActions.Awaiting(() => f.Provider.SubmitFungibleCreationAsync(appended)).Should().ThrowAsync<InvalidOperationException>();
        f.Rpc.Submissions.Should().BeEmpty();
    }

    [Fact]
    public async Task ConfirmedCreationOnARealIndexerPageWithNextTokenIsConfirmed()
    {
        using var f = new Fixture();
        var prepared = (await f.Provider.PrepareFungibleCreationAsync(await f.Quoted())).Result!;
        f.Rpc.RealIndexerShape = true;
        f.Rpc.Continuation = AlgorandIndexerFixtures.AlgonodeTxidNextToken;
        (await f.Provider.ObserveFungibleCreationAsync(prepared)).Result!.Verdict.Should().Be("Pending", "nothing is indexed yet");
        await f.Provider.SubmitFungibleCreationAsync(prepared);
        var observed = await f.Provider.ObserveFungibleCreationAsync(prepared);
        observed.IsError.Should().BeFalse(observed.Message);
        observed.Result!.Verdict.Should().Be("Confirmed");
        observed.Result.AssetId.Should().Be("18446744073709551615");
    }

    [Fact]
    public async Task AlreadyInLedgerRejectionIsTreatedAsSubmittedAndObservationCompletes()
    {
        using var f = new Fixture();
        var prepared = (await f.Provider.PrepareFungibleCreationAsync(await f.Quoted())).Result!;
        await f.Provider.SubmitFungibleCreationAsync(prepared);
        f.Rpc.RejectAsInLedger = true;
        f.Rpc.Continuation = AlgorandIndexerFixtures.AlgonodeTxidNextToken;
        await FluentActions.Awaiting(() => f.Provider.SubmitFungibleCreationAsync(prepared)).Should().NotThrowAsync();
        (await f.Provider.ObserveFungibleCreationAsync(prepared)).Result!.Verdict.Should().Be("Confirmed");
    }

    /// <summary>An indexed acfg receipt that created exactly the intent's asset, matched by lease or note.</summary>
    private static Dictionary<string, object> Created(FungibleCreationIntent intent, string id, string matchField, string matchValue, ulong asset, ulong round,
        ulong? total = null) => new()
    {
        ["id"] = id, [matchField] = matchValue, ["created-asset-index"] = asset, ["confirmed-round"] = round,
        ["asset-config-transaction"] = new Dictionary<string, object>
        {
            ["asset-id"] = 0, ["params"] = new Dictionary<string, object>
            {
                ["creator"] = intent.CreatorAddress, ["total"] = total ?? ulong.Parse(intent.TotalBaseUnits), ["decimals"] = intent.Decimals,
                ["name"] = intent.Name, ["unit-name"] = intent.UnitName,
            },
        },
    };

    private static FungibleCreationIntent WithKey(FungibleCreationIntent intent, ChainNetwork network = ChainNetwork.Devnet, string? maxFee = "1000")
        => intent with { ReplayKeyHex = FungibleCreationIdentity.GenesisReplayKeyHex("Algorand", network, "platform"), MaxNetworkFeeBaseUnits = maxFee };

    [Fact]
    public async Task OverlappingLeaseRejectionIsANonTerminalWaitThenObserveOutcome()
    {
        using var f = new Fixture();
        var prepared = (await f.Provider.PrepareFungibleCreationAsync(await QuotedWithKey(f))).Result!;
        f.Rpc.RejectAsLeaseInUse = true;
        await FluentActions.Awaiting(() => f.Provider.SubmitFungibleCreationAsync(prepared)).Should().ThrowAsync<FungibleCreationLeaseInUseException>();
        (await f.Provider.ObserveFungibleCreationAsync(prepared)).Result!.Verdict.Should().Be("Pending");
    }

    private static async Task<FungibleCreationIntent> QuotedWithKey(Fixture f)
    {
        var keyed = WithKey(f.Intent());
        return keyed with { Quote = (await f.Provider.QuoteFungibleCreationAsync(keyed)).Result! };
    }

    [Fact]
    public async Task ReplayKeyLookupFindsConfirmedCreationByCreatorAndLeaseOnly()
    {
        using var f = new Fixture();
        var keyed = WithKey(f.Intent());
        var lease = Convert.ToBase64String(FungibleCreationIdentity.ReplayKeyBytes(keyed)!);
        f.Rpc.CreatorHistory =
        [
            new Dictionary<string, object> { ["id"] = "OTHER", ["lease"] = Convert.ToBase64String(new byte[32]), ["created-asset-index"] = 7 },
            Created(keyed, "MATCH", "lease", lease, 42, 123),
        ];
        var found = (await f.Provider.FindFungibleCreationByReplayKeyAsync(keyed)).Result!;
        (found.Verdict, found.TransactionId, found.AssetId, found.ConfirmedRound).Should().Be(("Confirmed", "MATCH", "42", "123"));
        f.Rpc.CreatorHistory = [Created(keyed, "WRONG-TOTAL", "lease", lease, 43, 124, total: 1)];
        var conflicting = (await f.Provider.FindFungibleCreationByReplayKeyAsync(keyed, 99)).Result!;
        (conflicting.Verdict, conflicting.AssetId).Should().Be(("NeedsOperator", null), "a key match that created a different asset is never found");
        f.Rpc.CreatorHistory = [new Dictionary<string, object> { ["id"] = "OTHER", ["lease"] = Convert.ToBase64String(new byte[32]), ["created-asset-index"] = 7 }];
        f.Rpc.Round = 100;
        (await f.Provider.FindFungibleCreationByReplayKeyAsync(keyed, 99)).Result!.Verdict.Should().Be("Absent");
        (await f.Provider.FindFungibleCreationByReplayKeyAsync(keyed, 100)).Result!.Verdict.Should().Be("Pending");
        (await f.Provider.FindFungibleCreationByReplayKeyAsync(keyed)).Result!.Verdict.Should().Be("NeedsOperator");
        f.Rpc.HistoryContinuation = "more";
        (await f.Provider.FindFungibleCreationByReplayKeyAsync(keyed, 99)).Result!.Verdict.Should().Be("NeedsOperator");
        f.Rpc.HistoryContinuation = 7;
        (await f.Provider.FindFungibleCreationByReplayKeyAsync(keyed, 99)).Result!.Verdict.Should().Be("NeedsOperator");
    }

    [Fact]
    public async Task LegacyUnleasedIntentIsFoundByIntentHashNote()
    {
        using var f = new Fixture();
        var legacy = f.Intent();
        var note = Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes(FungibleCreationIdentity.IntentHash(legacy)));
        f.Rpc.CreatorHistory = [Created(legacy, "LEGACY", "note", note, 9, 5)];
        var found = (await f.Provider.FindFungibleCreationByReplayKeyAsync(legacy)).Result!;
        (found.Verdict, found.AssetId).Should().Be(("Confirmed", "9"));
    }

    [Fact]
    public async Task IndexerFailureIsReportedAsNeedsOperatorWithoutThrowing()
    {
        using var f = new Fixture();
        f.Rpc.CreatorHistory = [];
        f.Rpc.HistoryServerError = true;
        var result = await f.Provider.FindFungibleCreationByReplayKeyAsync(WithKey(f.Intent()), 1);
        result.IsError.Should().BeFalse();
        result.Result!.Verdict.Should().Be("NeedsOperator");
        result.Result.EvidenceJson.Should().Contain("error");
    }

    [Fact]
    public async Task SimulateReturnsAlgodHttpFailureInThePreviewWithoutThrowing()
    {
        using var f = new Fixture();
        f.Rpc.SimulateServerError = true;
        var preview = (await ((IFungibleCreationModule)f.Provider).SimulateFungibleCreationAsync(WithKey(f.Intent()))).Result!;
        preview.WouldSucceed.Should().BeFalse();
        preview.FailureMessage.Should().Contain("500");
    }

    private async Task<byte[]?> PreparedLease(Fixture f, FungibleCreationIntent keyed)
    {
        var quoted = keyed with { Quote = (await f.Provider.QuoteFungibleCreationAsync(keyed)).Result! };
        var prepared = (await f.Provider.PrepareFungibleCreationAsync(quoted)).Result!;
        return Encoder.DecodeFromMsgPack<SignedTransaction>(Convert.FromBase64String(prepared.SignedTransactionBase64)).Tx.Lease;
    }

    [Fact]
    public async Task GenesisLeaseIsDeterministicPerNetworkAndAbsentWithoutReplayKey()
    {
        using var f = new Fixture();
        var lease = await PreparedLease(f, WithKey(f.Intent()));
        lease.Should().Equal(FungibleCreationIdentity.ReplayKeyBytes(WithKey(f.Intent())));
        lease.Should().NotEqual(FungibleCreationIdentity.ReplayKeyBytes(WithKey(f.Intent(), ChainNetwork.Testnet)));
        using var other = new Fixture();
        (await PreparedLease(other, WithKey(other.Intent()))).Should().Equal(lease);
        using var plain = new Fixture();
        (await PreparedLease(plain, plain.Intent())).Should().BeNullOrEmpty();
    }

    [Fact]
    public async Task FeeAboveCapRefusesBeforeCustodyAndMalformedKeyRefuses()
    {
        using var f = new Fixture();
        (await f.Provider.QuoteFungibleCreationAsync(WithKey(f.Intent(), maxFee: "999"))).IsError.Should().BeTrue();
        (await f.Provider.QuoteFungibleCreationAsync(WithKey(f.Intent()) with { ReplayKeyHex = "ABC" })).IsError.Should().BeTrue();
        (await f.Provider.QuoteFungibleCreationAsync(WithKey(f.Intent()))).IsError.Should().BeFalse();
        f.Signatures.Should().Be(0);
    }

    [Theory]
    [InlineData(null, true)]
    [InlineData("overspend", false)]
    public async Task SimulateReportsOutcomeAndPostsUnsignedMsgpackToAlgod(string? failure, bool succeeds)
    {
        using var f = new Fixture();
        f.Rpc.SimulationFailure = failure;
        var preview = (await ((IFungibleCreationModule)f.Provider).SimulateFungibleCreationAsync(WithKey(f.Intent()))).Result!;
        preview.WouldSucceed.Should().Be(succeeds);
        preview.FailureMessage.Should().Be(failure);
        preview.NetworkFeeBaseUnits.Should().Be("1000");
        preview.ReservedBalanceBaseUnits.Should().Be("100000");
        preview.ValidFromPosition.Should().Be("100");
        preview.ValidUntilPosition.Should().Be("1100");
        preview.Asset.TotalBaseUnits.Should().Be("18446744073709551615");
        byte[] Text(string value) => System.Text.Encoding.ASCII.GetBytes(value);
        byte[] header = [0x82, 0xb6, .. Text("allow-empty-signatures"), 0xc3, 0xaa, .. Text("txn-groups"), 0x91, 0x81,
            0xa4, .. Text("txns"), 0x91];
        var body = f.Rpc.SimulateBody!;
        body.Take(header.Length).Should().Equal(header);
        var unsigned = Encoder.DecodeFromMsgPack<SignedTransaction>(body[header.Length..]);
        unsigned.Sig.Should().BeNull();
        unsigned.Tx.Lease.Should().Equal(FungibleCreationIdentity.ReplayKeyBytes(WithKey(f.Intent())));
        f.Rpc.Submissions.Should().BeEmpty();
        f.Signatures.Should().Be(0);
    }

    private sealed class Fixture : IDisposable
    {
        private readonly AlgoAccount _account = new();
        private readonly ServiceProvider _services;
        private readonly Guid _actor = Guid.NewGuid();
        private readonly Guid _wallet = Guid.NewGuid();
        public readonly MemoryPreparationStore Store = new();
        public readonly Rpc Rpc = new();
        public readonly AlgorandProvider Provider;
        public int Signatures;
        public bool WrongSigningKey;
        public bool HoldFirstSignature;
        public readonly TaskCompletionSource FirstSignatureEntered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly TaskCompletionSource ReleaseFirstSignature = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Fixture()
        {
            var custody = new Mock<IKeyCustodyService>(MockBehavior.Strict);
            custody.Setup(service => service.WithSigningKeyAsync(It.IsAny<SigningContext>(), It.IsAny<Func<byte[], Task<AZOAResult<byte[]>>>>()))
                .Returns(async (SigningContext context, Func<byte[], Task<AZOAResult<byte[]>>> sign) =>
                {
                    Store.Rows.Should().ContainSingle("the unsigned plan must win before custody");
                    context.UserId.Should().Be(_actor);
                    if (Interlocked.Increment(ref Signatures) == 1 && HoldFirstSignature)
                    {
                        FirstSignatureEntered.TrySetResult();
                        await ReleaseFirstSignature.Task.WaitAsync(TimeSpan.FromSeconds(10));
                    }
                    var account = WrongSigningKey ? new AlgoAccount() : _account;
                    return AZOAResult<AZOAResult<byte[]>>.Success(await sign(account.KeyPair.ClearTextPrivateKey));
                });
            _services = new ServiceCollection().AddSingleton<INativePreparationStore>(Store).BuildServiceProvider();
            var config = new ConfigurationBuilder().AddJsonFile("appsettings.json").AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Blockchain:DefaultNetwork"] = "devnet", ["Blockchain:Chains:0:ChainType"] = "Algorand",
                ["Blockchain:Chains:0:Devnet:IsEnabled"] = "true", ["Blockchain:Chains:0:Devnet:NodeUrl"] = "http://algod.test/",
                ["Blockchain:Chains:0:Devnet:IndexerUrl"] = "http://indexer.test/",
            }).Build();
            Provider = new AlgorandProvider(config, NullLogger<AlgorandProvider>.Instance,
                new TransactionSignerFactory([new AlgorandTransactionSigner()]), keyService: null, custodyService: custody.Object,
                custodyScopeFactory: _services.GetRequiredService<IServiceScopeFactory>(), httpMessageHandler: Rpc);
        }

        public FungibleCreationIntent Intent() => new("fixture-create", 0, _actor, null, "Algorand", ChainNetwork.Devnet,
            _account.Address.EncodeAsString(), SigningContext.ForUser(_actor, _wallet) with { Scope = AzoaScopes.TokenCreateSign }, "Asset", "AST", "18446744073709551615", 19,
            false, "", "", "", "");
        public async Task<FungibleCreationIntent> Quoted()
        {
            var intent = Intent();
            return intent with { Quote = (await Provider.QuoteFungibleCreationAsync(intent)).Result! };
        }
        public void Dispose() { _services.Dispose(); Rpc.Dispose(); }
    }

    private sealed class MemoryPreparationStore : INativePreparationStore
    {
        public Dictionary<string, NativePreparation> Rows { get; } = new();
        public Task<NativePreparation?> GetAsync(string id, CancellationToken ct = default)
        { lock (Rows) return Task.FromResult(Rows.GetValueOrDefault(id)); }
        public Task<NativePreparation> ClaimAsync(NativePreparation candidate, CancellationToken ct = default)
        { lock (Rows) { Rows.TryAdd(candidate.Id, candidate); return Task.FromResult(Rows[candidate.Id]); } }
        public Task<NativePreparation> SavePreparedAsync(string id, string intentHash, string preparedJson, CancellationToken ct = default)
        { lock (Rows) { Rows[id].IntentHash.Should().Be(intentHash); Rows[id].PreparedJson ??= preparedJson; return Task.FromResult(Rows[id]); } }
    }

    private sealed class Rpc : HttpMessageHandler
    {
        public ulong Round = 100;
        public bool LoseResponse;
        public string? Continuation;
        public string? Tamper;
        public bool RealIndexerShape;
        public bool RejectAsInLedger;
        public readonly List<byte[]> Submissions = [];
        public string? SimulationFailure;
        public bool SimulateServerError;
        public bool RejectAsLeaseInUse;
        public object[]? CreatorHistory;
        public object? HistoryContinuation;
        public bool HistoryServerError;
        public byte[]? SimulateBody;
        private AssetCreateTransaction? _confirmed;
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var path = request.RequestUri!.AbsolutePath;
            if (request.Method == HttpMethod.Post && path == "/v2/transactions/simulate")
            {
                SimulateBody = await request.Content!.ReadAsByteArrayAsync(ct);
                if (SimulateServerError) return new HttpResponseMessage(HttpStatusCode.InternalServerError) { Content = new StringContent("boom") };
                return Reply(new Dictionary<string, object?> { ["version"] = 2, ["last-round"] = Round,
                    ["txn-groups"] = new[] { new Dictionary<string, object?> { ["failure-message"] = SimulationFailure } } });
            }
            if (request.Method == HttpMethod.Post && RejectAsLeaseInUse)
                return new HttpResponseMessage(HttpStatusCode.BadRequest)
                    { Content = new StringContent(JsonSerializer.Serialize(new { message = "TransactionPool.Remember: transaction overlapping lease AAAA, BBBB" })) };
            if (request.Method == HttpMethod.Get && CreatorHistory is not null && request.RequestUri!.Query.Contains("address="))
                if (HistoryServerError) return new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);
                else
                return Reply(new Dictionary<string, object?> { ["current-round"] = Round, ["transactions"] = CreatorHistory, ["next-token"] = HistoryContinuation });
            if (request.Method == HttpMethod.Post)
            {
                var wire = await request.Content!.ReadAsByteArrayAsync(ct);
                Submissions.Add(wire);
                _confirmed = (AssetCreateTransaction)Encoder.DecodeFromMsgPack<SignedTransaction>(wire).Tx;
                if (LoseResponse) throw new HttpRequestException("Lost successful RPC response.");
                // Real algod body for a re-broadcast of a confirmed transaction.
                if (RejectAsInLedger) return new HttpResponseMessage(HttpStatusCode.BadRequest)
                    { Content = new StringContent(JsonSerializer.Serialize(new { message = $"transaction already in ledger: {_confirmed.TxID()}" })) };
                return Reply(new { txId = _confirmed.TxID() });
            }
            if (path == "/v2/transactions/params") return Reply(new Dictionary<string, object>
            {
                ["fee"] = 0, ["min-fee"] = 1000, ["last-round"] = Round, ["genesis-id"] = "local-v1",
                ["genesis-hash"] = Convert.ToBase64String(new byte[32]), ["consensus-version"] = "test",
            });
            if (path.StartsWith("/v2/blocks/", StringComparison.Ordinal))
                return Reply(new Dictionary<string, object> { ["genesis-hash"] = Convert.ToBase64String(new byte[32]) });
            path.Should().Be("/v2/transactions");
            return Reply(new Dictionary<string, object?> { ["current-round"] = Round + 10,
                ["next-token"] = Continuation, ["transactions"] = _confirmed is null ? Array.Empty<object>() : [Receipt(_confirmed)] });
        }
        private Dictionary<string, object> Receipt(AssetCreateTransaction tx)
        {
            var receipt = BaseReceipt(tx);
            if (!RealIndexerShape) return receipt;
            // Extra fields testnet-idx.algonode.cloud returns for tx ZQRERI4C…VBFA (captured 2026-12-05; see AlgorandIndexerFixtures).
            foreach (var (key, value) in AlgorandIndexerFixtures.AlgonodeReceiptExtras) receipt[key] = value;
            return receipt;
        }
        private Dictionary<string, object> BaseReceipt(AssetCreateTransaction tx) => new()
        {
            ["id"] = tx.TxID(), ["tx-type"] = "acfg", ["sender"] = tx.Sender.EncodeAsString(),
            ["fee"] = Tamper == "malformed-fee" ? "not-a-number" : Tamper == "fee" ? 999UL : tx.Fee!.Value,
            ["first-valid"] = tx.FirstValid!.Value, ["last-valid"] = tx.LastValid!.Value,
            ["note"] = Convert.ToBase64String(tx.Note), ["confirmed-round"] = tx.FirstValid.Value + 1,
            ["created-asset-index"] = ulong.MaxValue, ["asset-config-transaction"] = new Dictionary<string, object>
            {
                ["asset-id"] = 0, ["params"] = new Dictionary<string, object>
                {
                    ["creator"] = Tamper == "creator" ? new AlgoAccount().Address.EncodeAsString() : tx.Sender.EncodeAsString(),
                    ["total"] = Tamper == "total" ? 1UL : ulong.MaxValue, ["decimals"] = 19,
                    ["name"] = "Asset", ["unit-name"] = "AST",
                },
            },
        };
        private static HttpResponseMessage Reply(object payload) => new(HttpStatusCode.OK) { Content = new StringContent(JsonSerializer.Serialize(payload)) };
    }
}
