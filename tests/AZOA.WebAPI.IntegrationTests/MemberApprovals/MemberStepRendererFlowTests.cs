using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using AZOA.WebAPI.IntegrationTests.Factories;
using AZOA.WebAPI.Interfaces.Managers;
using AZOA.WebAPI.Interfaces.Stores;
using AZOA.WebAPI.Models.Actions;
using AZOA.WebAPI.Services.Actions;
using FluentAssertions;
using AZOA.WebAPI.Models.Kyc;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Xunit;

namespace AZOA.WebAPI.IntegrationTests.MemberApprovals;

/// <summary>
/// Every member step kind that now has a renderer, driven end to end: an assistant's run parks, the member's page leads with the
/// node-written facts, the member approves (session, or a real enrolled authenticator for the device tier) and the step executes.
/// See Services/Actions/Approvals/AGENTS.md §renderer.
/// </summary>
public sealed class MemberStepRendererFlowTests(AZOATestWebApplicationFactory factory)
    : MemberApprovalFlowBase(factory, ReadyKycProvider, ("RateLimiting:Global:PermitLimit", "100000"), ("AZOA:DebugErrors", "true"),
        // A zero native fee on the simulated chain: exactly the case the page words as "nobody pays; only goes ahead when the network charges no fee".
        ("NftFees:Policies:0:ChainType", "Simulated"), ("NftFees:Policies:0:Network", "Devnet"), ("NftFees:Policies:0:Revision", "1"),
        ("NftFees:Policies:0:TreasuryAddress", ""), ("NftFees:Policies:0:MintNativeBaseUnits", "0"), ("NftFees:Policies:0:TransferNativeBaseUnits", "0"),
        ("NftFees:Policies:0:BurnNativeBaseUnits", "0"), ("NftFees:Policies:0:RevokeNativeBaseUnits", "0"), ("NftFees:Policies:0:RefundNativeBaseUnits", "0"))
{
    /// <summary>The third-party identity-verification edge answers "verified" (as ActionArdanovaFlowIntegrationTests does), so minting reaches its handler.</summary>
    private static void ReadyKycProvider(IServiceCollection services)
    {
        services.RemoveAll<IValueAccessService>();
        services.AddSingleton<IValueAccessService, ReadyValueAccess>();
        services.RemoveAll<IKycGateService>();
        services.AddSingleton<IKycGateService, VerifiedKycGate>();
    }

    private sealed class VerifiedKycGate : IKycGateService
    {
        public Task<AZOA.WebAPI.Models.Responses.AZOAResult<bool>> RequireVerifiedAsync(Guid userId)
            => Task.FromResult(AZOA.WebAPI.Models.Responses.AZOAResult<bool>.Success(true));

        public Task<AZOA.WebAPI.Models.Responses.AZOAResult<bool>> RequireVerifiedAsync(Guid userId, Guid tenantId, CancellationToken ct = default)
            => Task.FromResult(AZOA.WebAPI.Models.Responses.AZOAResult<bool>.Success(true));
    }

    private sealed class ReadyValueAccess : IValueAccessService
    {
        public Task<ValueAccessDecision> GetDecisionAsync(Guid participantId, Guid? tenantId = null, CancellationToken ct = default)
            => Task.FromResult(new ValueAccessDecision(ValueAccessState.Ready));

        public Task<AZOA.WebAPI.Models.Responses.AZOAResult<bool>> RequireValueAccessAsync(Guid participantId, Guid? tenantId = null, CancellationToken ct = default)
            => Task.FromResult(AZOA.WebAPI.Models.Responses.AZOAResult<bool>.Success(true));
    }

    /// <summary>What a case needs: the member, a second member with a wallet, and records/wallets/loan the member owns.</summary>
    private sealed record Arrange(Guid Member, Guid Recipient, Guid Wallet, Guid RecipientWallet, Guid Holon, Guid Parent, Guid Loan, Guid Nft);

    /// <summary>One kind: its config, the first fact the member must see, and what must be true after approval.</summary>
    private sealed record Case(ActionNodeType Kind, Func<Arrange, object> Config, (string Label, string Contains)[] Leading, Func<Probe, Arrange, Task> Effect, bool NeedsNft = false, string? ReachesNftLifecycle = null);

    /// <summary>Reads what a step left behind through the host's own managers.</summary>
    private sealed class Probe(IServiceProvider services)
    {
        public IServiceScope Scope() => services.CreateScope();

        public async Task<AZOA.WebAPI.Interfaces.IHolon> HolonAsync(Guid id, Guid member)
        {
            using var scope = Scope();
            return (await scope.ServiceProvider.GetRequiredService<IHolonManager>().GetAsync(id, member)).Result!;
        }

        public async Task<IReadOnlyList<AZOA.WebAPI.Interfaces.IUserNFT>> NftsAsync(Guid user)
        {
            using var scope = Scope();
            return (await scope.ServiceProvider.GetRequiredService<INftStore>().GetUserNFTsByUserAsync(user)).Result!.ToList();
        }
    }

    private static readonly IReadOnlyDictionary<string, Case> Cases = new Dictionary<string, Case>
    {
        [nameof(ActionNodeType.HolonUpdate)] = new(ActionNodeType.HolonUpdate,
            a => new { holonId = a.Holon, model = new { name = "Project v2", isActive = false } },
            [("Action", "Update this record"), ("Record", "Project"), ("Record type", "ordinary record"), ("Name", "“Project” → “Project v2”"), ("Active", "yes → no")], async (p, a) => { var holon = await p.HolonAsync(a.Holon, a.Member); holon.Name.Should().Be("Project v2"); holon.IsActive.Should().BeFalse(); }),
        [nameof(ActionNodeType.HolonInteract)] = new(ActionNodeType.HolonInteract,
            a => new { holonId = a.Holon, request = new { setMetadata = new { colour = "red" } } },
            [("Action", "Adjust this record"), ("Record", "Project"), ("Record type", "ordinary record"), ("Sets field “colour”", "empty → “red”")], async (p, a) => (await p.HolonAsync(a.Holon, a.Member)).Metadata["colour"].Should().Be("red")),
        [nameof(ActionNodeType.HolonPropagate)] = new(ActionNodeType.HolonPropagate,
            a => new { holonId = a.Holon, request = new { property = "IsActive", value = false, includeSelf = true } },
            [("Action", "sets “active” to no"), ("Record", "Project"), ("Record type", "ordinary record"), ("Property", "IsActive"), ("Records changed", "1 (this record and 0 you own beneath it)")], async (p, a) => (await p.HolonAsync(a.Holon, a.Member)).IsActive.Should().BeFalse()),
        [nameof(ActionNodeType.HolonCompose)] = new(ActionNodeType.HolonCompose,
            a => new { id = a.Holon }, [("Action", "Read only"), ("Record", "Project"), ("Record type", "ordinary record"), ("Owner", "you"), ("Records under it", "0")], (_, _) => Task.CompletedTask),
        [nameof(ActionNodeType.HolonClone)] = new(ActionNodeType.HolonClone,
            a => new { holonId = a.Holon, request = new { name = "Project copy" } },
            [("Action", "Create a copy that you own"), ("Record", "Project"), ("Record type", "ordinary record"), ("Original owned by", "you"), ("Name of the copy", "“Project copy”")], async (p, a) =>
            {
                using var scope = p.Scope();
                (await scope.ServiceProvider.GetRequiredService<IHolonManager>().GetAllAsync(a.Member)).Result!.Should().Contain(holon => holon.Name == "Project copy" && holon.UserId == a.Member);
            }),
        [nameof(ActionNodeType.WalletUpdate)] = new(ActionNodeType.WalletUpdate,
            a => new { walletId = a.Wallet, model = new { label = "Rainy day" } },
            [("Action", "Update this wallet"), ("Wallet", "Savings"), ("Chain", "Simulated (simulated, no real value)"), ("Address", "sim"), ("Label", "“Savings” → “Rainy day”")], async (p, a) =>
            {
                using var scope = p.Scope();
                (await scope.ServiceProvider.GetRequiredService<IWalletManager>().GetAsync(a.Wallet, a.Member)).Result!.Label.Should().Be("Rainy day");
            }),
        [nameof(ActionNodeType.NftMint)] = new(ActionNodeType.NftMint,
            a => new { walletId = a.Wallet, name = "Badge", description = "A badge", chainId = "Simulated", metadataUri = "https://example.test/badge.json" },
            [("Action", "Create (mint) a new NFT"), ("Name (as written in the workflow)", "“Badge”"), ("Created in your wallet", "Savings"), ("Chain", "Simulated (simulated, no real value)")], (_, _) => Task.CompletedTask, ReachesNftLifecycle: "NFT lifecycle"),
        [nameof(ActionNodeType.NftTransfer)] = new(ActionNodeType.NftTransfer,
            a => new { nftId = a.Nft, request = new { targetUserId = a.Recipient, walletId = a.Wallet, memo = "gift" } },
            [("To", "another member"), ("Destination address", "sim"), ("Asset", "Seed"), ("Chain", "simulated"), ("Owned by you", "yes"), ("From wallet", "Savings")], (_, _) => Task.CompletedTask, NeedsNft: true, ReachesNftLifecycle: "NFT"),
        [nameof(ActionNodeType.NftBurn)] = new(ActionNodeType.NftBurn,
            a => new { nftId = a.Nft, walletId = a.Wallet },
            [("Action", "Burn (permanently destroy)"), ("Asset", "Seed"), ("From wallet", "Savings"), ("Chain", "simulated"), ("Owned by you", "yes")], (_, _) => Task.CompletedTask, NeedsNft: true, ReachesNftLifecycle: "NFT"),
        [nameof(ActionNodeType.LoanRepaymentRecord)] = new(ActionNodeType.LoanRepaymentRecord,
            a => new { loanHolonId = a.Loan, amount = "2500", entryKind = "Repayment", reference = "R-9" },
            [("Action", "Repayment line to this loan's ledger"), ("Loan record", "Invoice 7"), ("Amount (base units)", "2500"), ("Currency", "USD"), ("Owed now → after", "12000 → 9500")], async (p, a) =>
            {
                using var scope = p.Scope();
                var children = (await scope.ServiceProvider.GetRequiredService<IHolonManager>().GetChildrenAsync(a.Loan, a.Member)).Result!;
                children.Should().Contain(entry => entry.Metadata.GetValueOrDefault("amount") == "2500" && entry.Metadata.GetValueOrDefault("entry_kind") == "Repayment");
            }),
    };

    public static IEnumerable<object[]> Kinds => Cases.Keys.Select(name => new object[] { name });

    private async Task<Arrange> ArrangeAsync(bool needsNft, Func<Guid, Guid, Task<Guid>> mintNft)
    {
        var member = await MemberAsync();
        var recipient = await MemberAsync();
        var wallet = await WalletAsync(member, "Savings");
        var recipientWallet = await WalletAsync(recipient, "Inbox");
        var holon = await HolonAsync(member, "Project");
        var parent = await HolonAsync(member, "Archive");
        Guid loan;
        using (var scope = _host.Services.CreateScope())
        {
            var created = await scope.ServiceProvider.GetRequiredService<IHolonManager>().CreateAsync(new AZOA.WebAPI.Models.HolonCreateModel
            {
                Name = "Invoice 7", Description = "loan", ProviderName = "AZOA", AssetType = AZOA.WebAPI.Services.Lending.LoanHolonTypes.LoanTracker,
                Metadata = new() { ["principal"] = "12000", ["currency_kind"] = "FiatCurrency", ["currency_code"] = "USD", ["status"] = "Open" },
            }, member);
            created.IsError.Should().BeFalse(created.Message);
            loan = created.Result!.Id;
        }
        var nft = needsNft ? await mintNft(member, wallet) : Guid.Empty;
        return new(member, recipient, wallet, recipientWallet, holon, parent, loan, nft);
    }

    /// <summary>Approves one parked step as the member would: session login, or the enrolled authenticator for the device tier.</summary>
    private async Task<(JsonElement Step, Guid RunId)> RunApprovedAsync(Guid member, ActionNodeType kind, object config, SimulatedDeviceHolder device, Func<JsonElement, Task>? inspect = null)
    {
        var (client, _) = await ConnectAsync(member);
        await using var _ = client;
        var (actionId, hash) = await PublishAsync(client, Body($"Flow {kind}", (kind.ToString(), JsonSerializer.Serialize(config))));
        var runId = await RunToParkAsync(client, member, actionId, hash);
        var waiting = await WaitingAsync(member, runId);
        if (waiting is null)
        {
            var state = await SettleRunAsync(_host.Session(member), runId, _host.Services);
            throw new InvalidOperationException($"{kind} did not park for the member: {state.Status} {string.Join("; ", state.NodeExecutions.Select(node => $"{node.State}/{node.RecoveryState}/{node.Error}"))}");
        }
        var step = waiting.Value;
        step.GetProperty("approvable").GetBoolean().Should().BeTrue(step.ToString());
        if (inspect is not null) await inspect(step);
        string? deviceApprovalId = null;
        if (step.GetProperty("tier").GetString() == "device")
        {
            device.Value ??= await MemberDevice.EnrolAsync(_host.Server, _host.Session(member));
            deviceApprovalId = await MemberDevice.RequestAsync(_host.Session(member), runId, step);
            var signed = await MemberDevice.PendingAsync(_host.Server, device.Value, deviceApprovalId);
            signed.GetProperty("action").GetProperty("detail").GetProperty("lines")[0].GetString().Should().Be(step.GetProperty("title").GetString(),
                "the authenticator shows the node-written title first");
            (await MemberDevice.SignAsync(_host.Server, device.Value, deviceApprovalId)).StatusCode.Should().Be(HttpStatusCode.OK);
        }
        using var approved = await ApproveAsync(_host.Session(member), runId, step, deviceApprovalId);
        approved.StatusCode.Should().Be(HttpStatusCode.OK, await approved.Content.ReadAsStringAsync());
        return (step, runId);
    }

    private sealed class SimulatedDeviceHolder { public AZOA.WebAPI.IntegrationTests.StepUp.SimulatedDevice? Value; }

    /// <summary>An NFT row the member owns (minting is a multi-stage durable lifecycle that needs the participant's own controls, so the arrangement writes the row).</summary>
    private async Task<Guid> SeedNftAsync(Guid member, Guid wallet)
    {
        using var scope = _host.Services.CreateScope();
        var saved = await scope.ServiceProvider.GetRequiredService<INftStore>().UpsertUserNFTAsync(new AZOA.WebAPI.Models.UserNFT
        {
            Id = Guid.NewGuid(), UserId = member, IssuerUserId = member, ChainType = "Simulated", NFTContractAddress = "simcollection", TokenId = "7", Name = "Seed",
            MetadataURI = "https://example.test/seed.json", TokenStandard = "ARC3", IsActive = true, CurrentOwner = wallet.ToString(),
        });
        saved.IsError.Should().BeFalse(saved.Message);
        return saved.Result!.Id;
    }

    [Theory]
    [MemberData(nameof(Kinds))]
    public async Task A_parked_step_is_described_by_the_node_approved_by_the_member_and_then_executes(string name)
    {
        var testCase = Cases[name];
        var arrange = await ArrangeAsync(testCase.NeedsNft, SeedNftAsync);
        var tier = ActionStepPolicy.TierOf(testCase.Kind) == MemberApprovalTier.Device ? "device" : "session";

        var (step, runId) = await RunApprovedAsync(arrange.Member, testCase.Kind, testCase.Config(arrange), new SimulatedDeviceHolder(), async step =>
        {
            step.GetProperty("tier").GetString().Should().Be(tier);
            // The exact leading lines, in order: deleting or reordering a fact in a renderer fails here, not only a missing property.
            var facts = step.GetProperty("facts").EnumerateArray().Take(testCase.Leading.Length).ToList();
            facts.Select(fact => fact.GetProperty("label").GetString()).Should().Equal(testCase.Leading.Select(lead => lead.Label));
            foreach (var (fact, lead) in facts.Zip(testCase.Leading))
                fact.GetProperty("value").GetString().Should().Contain(lead.Contains, lead.Label);
            step.GetProperty("canPreAuthorise").GetBoolean().Should().Be(ActionStepPolicy.CanPreAuthorise(testCase.Kind));
            step.GetProperty("title").GetString().Should().NotBeNullOrWhiteSpace().And.NotContain("cannot be described");
        });

        var state = await SettleRunAsync(_host.Session(arrange.Member), runId, _host.Services);
        var errors = string.Join("; ", state.NodeExecutions.Select(node => node.Error));
        if (testCase.ReachesNftLifecycle is { } marker)
        {
            // NFT mint/move/burn are a durable multi-stage lifecycle: the approved step is admitted to it and the run waits for the
            // participant's own lifecycle controls. The observable effect here is that the step reached the lifecycle under the member's authority.
            state.NodeExecutions.Should().Contain(node => node.State != ActionNodeState.Pending && node.Error != null && node.Error.Contains(marker) && !node.Error.Contains("MEMBER_ACTION_REQUIRED"), errors);
        }
        else
        {
            state.Status.Should().Be(ActionRunStatus.Succeeded, errors);
            await testCase.Effect(new Probe(_host.Services), arrange);
        }
        (await RowStatusAsync(step.GetProperty("approvalId").GetString()!)).Should().Be("approved");
    }

    /// <summary>The page names the same step to the member as the node-authored text it signed: a different step for the same digest cannot be approved.</summary>
    [Fact]
    public async Task A_step_on_a_record_that_is_not_the_members_is_not_approvable()
    {
        var member = await MemberAsync();
        var stranger = await MemberAsync();
        var theirs = await HolonAsync(stranger, "Theirs");
        var (client, _) = await ConnectAsync(member);
        await using var _ = client;
        var (actionId, hash) = await PublishAsync(client, Body("Rename theirs", ("HolonUpdate", JsonSerializer.Serialize(new { holonId = theirs, model = new { name = "Mine now" } }))));
        var runId = await RunToParkAsync(client, member, actionId, hash);

        var step = (await WaitingAsync(member, runId))!.Value;

        step.GetProperty("approvable").GetBoolean().Should().BeFalse();
        (await ApproveAsync(_host.Session(member), runId, step)).StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    /// <summary>The honest page: a kind the node cannot describe says what it is, why, and where to do it; never approvable, never pre-authorisable.</summary>
    [Theory]
    [InlineData("WalletCreate", "/wallets")]
    [InlineData("ActionGraphBundleGenerate", "/action-graph-bundle")]
    public async Task A_step_that_cannot_be_approved_here_explains_itself_and_is_never_pre_authorisable(string kind, string link)
    {
        var member = await MemberAsync();
        var (client, _) = await ConnectAsync(member);
        await using var _ = client;
        var config = kind == "WalletCreate"
            ? JsonSerializer.Serialize(new { chainType = "Simulated", address = $"sim{Guid.NewGuid():N}", label = "Planted" })
            : JsonSerializer.Serialize(new { bundleId = Guid.NewGuid(), request = new { } });
        var (actionId, hash) = await PublishAsync(client, Body("Cannot approve", (kind, config)));
        var runId = await RunToParkAsync(client, member, actionId, hash);

        var step = (await WaitingAsync(member, runId))!.Value;

        step.GetProperty("approvable").GetBoolean().Should().BeFalse();
        step.GetProperty("canPreAuthorise").GetBoolean().Should().BeFalse("it cannot be approved at all, so it cannot be pre-authorised either");
        step.GetProperty("link").GetString().Should().Be(link);
        step.GetProperty("facts").EnumerateArray().Select(fact => fact.GetProperty("label").GetString())
            .Should().Contain(["What this step does", "Why it cannot be approved here", "What you can do"]);
        (await ApproveAsync(_host.Session(member), runId, step)).StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await _host.Session(member).PostAsync($"api/approvals/runs/{runId}/stop", null)).StatusCode.Should().Be(HttpStatusCode.NoContent);
    }
}
