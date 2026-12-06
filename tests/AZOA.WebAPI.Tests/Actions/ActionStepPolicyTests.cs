using Moq;
using AZOA.WebAPI.Models.Actions;
using AZOA.WebAPI.Services.Actions;
using AZOA.WebAPI.Services.Actions.Approvals;
using FluentAssertions;

namespace AZOA.WebAPI.Tests.Actions;

/// <summary>The engine step policy (auto/member, tiers, never-list) and the node-authored renderer; see Services/Actions/Approvals/AGENTS.md.</summary>
public sealed class ActionStepPolicyTests
{
    [Fact]
    public void Every_step_kind_is_classified_explicitly()
    {
        var unclassified = Enum.GetValues<ActionNodeType>().Where(kind => !ActionStepPolicy.Classes.ContainsKey(kind)).ToArray();

        unclassified.Should().BeEmpty("a new step kind must be classified auto or member in ActionStepPolicy.Classes (an unclassified kind parks as member)");
    }

    [Theory]
    [InlineData(ActionNodeType.WalletDelete)]
    [InlineData(ActionNodeType.WalletCreate)]
    [InlineData(ActionNodeType.WalletSetDefault)]
    [InlineData(ActionNodeType.GovernanceVote)]
    [InlineData(ActionNodeType.LoanOpen)]
    [InlineData(ActionNodeType.HolonDelete)]
    [InlineData(ActionNodeType.HolonMoveSubtree)]
    [InlineData(ActionNodeType.Transfer)]
    public void Profile_changing_and_signing_steps_wait_for_the_member(ActionNodeType kind)
        => ActionStepPolicy.Classify(kind).Should().Be(ActionStepClass.Member);

    /// <summary>D2/D3 per kind: (kind, class, tier, pre-authorisable). Economic and custody kinds need the device and are never pre-authorised.</summary>
    [Theory]
    [InlineData(ActionNodeType.HolonCreate, ActionStepClass.Auto, MemberApprovalTier.Session, false)]
    [InlineData(ActionNodeType.Emit, ActionStepClass.Auto, MemberApprovalTier.Session, false)]
    [InlineData(ActionNodeType.LoanOpen, ActionStepClass.Member, MemberApprovalTier.Device, false)]
    [InlineData(ActionNodeType.ActionGraphBundleDeploy, ActionStepClass.Member, MemberApprovalTier.Device, false)]
    [InlineData(ActionNodeType.GovernanceVote, ActionStepClass.Member, MemberApprovalTier.Session, false)]
    [InlineData(ActionNodeType.HolonMoveSubtree, ActionStepClass.Member, MemberApprovalTier.Session, true)]
    [InlineData(ActionNodeType.WalletDelete, ActionStepClass.Member, MemberApprovalTier.Device, false)]
    [InlineData(ActionNodeType.WalletSetDefault, ActionStepClass.Member, MemberApprovalTier.Device, false)]
    [InlineData(ActionNodeType.CredentialRevoke, ActionStepClass.Member, MemberApprovalTier.Device, false)]
    [InlineData(ActionNodeType.Transfer, ActionStepClass.Member, MemberApprovalTier.Device, false)]
    [InlineData(ActionNodeType.Hold, ActionStepClass.Member, MemberApprovalTier.Device, false)]
    [InlineData(ActionNodeType.GovernanceProposalCreate, ActionStepClass.Member, MemberApprovalTier.Device, false)]
    [InlineData(ActionNodeType.GovernanceTally, ActionStepClass.Member, MemberApprovalTier.Device, false)]
    public void Each_kind_has_its_class_tier_and_pre_authorisation_rule(ActionNodeType kind, ActionStepClass expectedClass, MemberApprovalTier tier, bool preAuthorisable)
    {
        ActionStepPolicy.Classify(kind).Should().Be(expectedClass);
        if (expectedClass == ActionStepClass.Member) ActionStepPolicy.TierOf(kind).Should().Be(tier);
        ActionStepPolicy.CanPreAuthorise(kind).Should().Be(preAuthorisable);
    }

    /// <summary>F1 over the whole registry: anything that may sign, moves value, creates debt, deploys, or touches wallets,
    /// credentials or governance is never Auto and never pre-authorisable; signing/value/debt/deploy/custody kinds are Device tier.</summary>
    /// <summary>R5, purely registry-driven: a kind is pre-authorisable only if allow-listed; an unlisted kind is Member + Device.</summary>
    [Fact]
    public void Only_allow_listed_kinds_are_pre_authorisable_and_unlisted_kinds_fail_safe()
    {
        foreach (var kind in Enum.GetValues<ActionNodeType>())
        {
            if (!ActionStepPolicy.PreAuthorisableKinds.Contains(kind)) ActionStepPolicy.CanPreAuthorise(kind).Should().BeFalse(kind.ToString());
            if (ActionStepPolicy.Classes.ContainsKey(kind)) continue;
            ActionStepPolicy.Classify(kind).Should().Be(ActionStepClass.Member, kind.ToString());
            ActionStepPolicy.TierOf(kind).Should().Be(MemberApprovalTier.Device, kind.ToString());
        }
        ActionStepPolicy.Classify((ActionNodeType)9999).Should().Be(ActionStepClass.Member);
        ActionStepPolicy.TierOf((ActionNodeType)9999).Should().Be(MemberApprovalTier.Device);
        ActionStepPolicy.CanPreAuthorise((ActionNodeType)9999).Should().BeFalse();
    }

    [Fact]
    public void No_consequential_kind_is_auto_or_pre_authorisable()
    {
        static bool Consequential(ActionNodeType kind) => ActionStepPolicy.MaySign(kind)
            || ActionNodeClassifications.For(kind).Kind == ActionNodeEffectKind.Economic
            || new[] { "Loan", "Wallet", "Credential", "Governance", "Deploy" }.Any(word => kind.ToString().Contains(word, StringComparison.Ordinal))
               && kind is not (ActionNodeType.WalletGet or ActionNodeType.WalletQuery or ActionNodeType.WalletGetPortfolio or ActionNodeType.LoanBalance);
        var offenders = Enum.GetValues<ActionNodeType>().Where(Consequential)
            .Where(kind => ActionStepPolicy.Classify(kind) == ActionStepClass.Auto || ActionStepPolicy.CanPreAuthorise(kind)).ToArray();
        offenders.Should().BeEmpty();
        Enum.GetValues<ActionNodeType>().Where(kind => ActionStepPolicy.Classify(kind) == ActionStepClass.Member
                && (ActionStepPolicy.MaySign(kind) || ActionStepPolicy.DebtAndDeployKinds.Contains(kind) || ActionStepPolicy.CustodyKinds.Contains(kind)))
            .Should().OnlyContain(kind => ActionStepPolicy.TierOf(kind) == MemberApprovalTier.Device);
    }

    [Fact]
    public void No_economic_or_custody_kind_is_pre_authorisable_or_session_tier()
    {
        var consequential = Enum.GetValues<ActionNodeType>().Where(kind => ActionStepPolicy.CustodyKinds.Contains(kind)
            || ActionNodeClassifications.For(kind).Kind == ActionNodeEffectKind.Economic);
        consequential.Should().OnlyContain(kind => !ActionStepPolicy.CanPreAuthorise(kind) && ActionStepPolicy.TierOf(kind) == MemberApprovalTier.Device);
    }

    [Fact]
    public void Every_member_step_kind_is_rendered_or_explicitly_not_approvable_here()
    {
        var unaccounted = ActionStepPolicy.Classes.Where(pair => pair.Value == ActionStepClass.Member).Select(pair => pair.Key)
            .Except(MemberStepRenderer.DescribableKinds).Except(MemberStepRenderer.NotApprovableHere).ToArray();

        unaccounted.Should().BeEmpty("a member step kind needs a renderer built from its own handler inputs, or an entry in MemberStepExplanations saying why it cannot be approved here");
        MemberStepRenderer.DescribableKinds.Intersect(MemberStepRenderer.NotApprovableHere).Should().BeEmpty();
        MemberStepRenderer.NotApprovableHere.Should().OnlyContain(kind => ActionStepPolicy.Classify(kind) == ActionStepClass.Member,
            "an explanation for an Auto kind would be dead text");
        foreach (var kind in MemberStepRenderer.NotApprovableHere)
        {
            var reason = MemberStepExplanations.Reason(kind)!;
            reason.Does.Should().NotBeNullOrWhiteSpace(kind.ToString());
            reason.Why.Should().NotBeNullOrWhiteSpace(kind.ToString());
            reason.Link?.Should().StartWith("/", "a link points at a first-party page, never off-site");
        }
    }

    /// <summary>Every property path of a config type: nested objects and collection elements recursed, whatever their namespace.</summary>
    private static IEnumerable<string> Paths(Type type, string prefix = "", int depth = 0)
    {
        foreach (var property in type.GetProperties(System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance).Where(p => p.CanWrite))
        {
            var target = Nullable.GetUnderlyingType(property.PropertyType) ?? property.PropertyType;
            if (target != typeof(string) && typeof(System.Collections.IEnumerable).IsAssignableFrom(target))
                target = target.IsArray ? target.GetElementType()! : target.GetGenericArguments().LastOrDefault() ?? typeof(object);
            var leaf = target.IsPrimitive || target.IsEnum || target == typeof(string) || target == typeof(Guid) || target == typeof(decimal)
                || target == typeof(DateTime) || target == typeof(DateTimeOffset) || target == typeof(object) || depth >= 3;
            if (leaf) yield return prefix + property.Name;
            else foreach (var nested in Paths(target, prefix + property.Name + ".", depth + 1)) yield return nested;
        }
    }

    [Fact]
    public void Every_config_property_of_a_rendered_kind_is_rendered_or_declared_irrelevant()
    {
        foreach (var kind in MemberStepRenderer.DescribableKinds)
        {
            var type = MemberStepRenderer.ConfigTypeOf(kind);
            type.Should().NotBeNull($"{kind} is approvable, so its renderer parses a config type");
            var registered = AZOA.WebAPI.Services.Actions.ActionNodeConfigRegistry.GetConfigType(kind);
            if (registered is not null) registered.Should().Be(type, $"{kind}: the renderer must parse the type the registry (and handler) validates");
            MemberStepRenderer.Coverage.Should().ContainKey(type!, $"{kind} is approvable, so its config type needs a coverage entry");
        }
        foreach (var (type, (rendered, irrelevant)) in MemberStepRenderer.Coverage)
        {
            // A declared path that names an object stands for every property beneath it (a carried fee approval is covered as a whole).
            var actual = Paths(type).ToList();
            var declared = rendered.Concat(irrelevant).SelectMany(path => actual.Contains(path) ? [path] : actual.Where(candidate => candidate.StartsWith(path + ".", StringComparison.Ordinal))).Distinct();
            actual.Should().BeEquivalentTo(declared, $"every property of {type.Name} must be rendered or declared not to affect the action");
        }
    }

    private sealed record Fixture(MemberStepRenderer Renderer, Guid Member, Guid WalletId, Guid Other, Guid NftId, Guid HolonId, Guid ParentId, Guid ProposalId, Guid LoanId);

    private static Fixture Setup(bool nftOwnedByMember = true, decimal balance = 0, string recipientName = "stranger", string nftName = "Badge", string? hostile = null)
    {
        string H(string value) => hostile is null ? value : value + hostile;
        Guid member = Guid.NewGuid(), walletId = Guid.NewGuid(), other = Guid.NewGuid(), nftId = Guid.NewGuid(), holonId = Guid.NewGuid(), parentId = Guid.NewGuid();
        var wallet = new AZOA.WebAPI.Models.Wallet { Id = walletId, UserId = member, ChainType = "Simulated", Address = H("simabc123"), Label = H("Savings"), EncryptedPrivateKey = "sealed" };
        var otherWallet = new AZOA.WebAPI.Models.Wallet { Id = Guid.NewGuid(), UserId = other, ChainType = "Simulated", Address = H("simrecipient") };
        var wallets = new Mock<AZOA.WebAPI.Interfaces.Managers.IWalletManager>();
        wallets.Setup(m => m.GetAsync(walletId, member, null)).ReturnsAsync(new AZOA.WebAPI.Models.Responses.AZOAResult<AZOA.WebAPI.Interfaces.IWallet> { Result = wallet });
        wallets.Setup(m => m.GetPortfolioAsync(walletId, member, null)).ReturnsAsync(new AZOA.WebAPI.Models.Responses.AZOAResult<AZOA.WebAPI.Models.Responses.PortfolioResult>
            { Result = new() { WalletId = walletId, Balance = balance, Symbol = H("SIM") } });
        var store = new Mock<AZOA.WebAPI.Interfaces.Stores.IWalletStore>();
        store.Setup(m => m.GetByIdAsync(walletId, default)).ReturnsAsync(new AZOA.WebAPI.Models.Responses.AZOAResult<AZOA.WebAPI.Interfaces.IWallet> { Result = wallet });
        store.Setup(m => m.GetByUserAsync(other, default)).ReturnsAsync(new AZOA.WebAPI.Models.Responses.AZOAResult<IEnumerable<AZOA.WebAPI.Interfaces.IWallet>> { Result = [otherWallet] });
        var users = new Mock<AZOA.WebAPI.Interfaces.Stores.IUserStore>();
        foreach (var (id, name) in new[] { (other, H(recipientName)), (member, H("me")) })
            users.Setup(m => m.GetByIdAsync(id, default)).ReturnsAsync(new AZOA.WebAPI.Models.Responses.AZOAResult<AZOA.WebAPI.Interfaces.IUser> { Result = new AZOA.WebAPI.Models.User { Id = id, Username = name } });
        var nfts = new Mock<AZOA.WebAPI.Interfaces.Stores.INftStore>();
        nfts.Setup(m => m.GetUserNFTByIdAsync(nftId, default)).ReturnsAsync(new AZOA.WebAPI.Models.Responses.AZOAResult<AZOA.WebAPI.Interfaces.IUserNFT>
            { Result = new AZOA.WebAPI.Models.UserNFT { Id = nftId, UserId = nftOwnedByMember ? member : other, ChainType = "Simulated", Name = H(nftName), TokenId = H("7"), NFTContractAddress = H("coll1") } });
        var holons = new Mock<AZOA.WebAPI.Interfaces.Managers.IHolonManager>();
        foreach (var id in new[] { holonId, parentId })
            holons.Setup(m => m.GetAsync(id, member, null)).ReturnsAsync(new AZOA.WebAPI.Models.Responses.AZOAResult<AZOA.WebAPI.Interfaces.IHolon> { Result = new AZOA.WebAPI.Models.Holon { Id = id, Name = H("Rec"), UserId = member } });
        holons.Setup(m => m.GetChildrenAsync(holonId, member, null)).ReturnsAsync(new AZOA.WebAPI.Models.Responses.AZOAResult<IEnumerable<AZOA.WebAPI.Interfaces.IHolon>>
            { Result = [new AZOA.WebAPI.Models.Holon { Id = Guid.NewGuid(), UserId = member }, new AZOA.WebAPI.Models.Holon { Id = Guid.NewGuid(), UserId = other }] });
        Guid proposalId = Guid.NewGuid(), loanId = Guid.NewGuid();
        holons.Setup(m => m.GetAsync(proposalId, member, null)).ReturnsAsync(new AZOA.WebAPI.Models.Responses.AZOAResult<AZOA.WebAPI.Interfaces.IHolon>
        {
            Result = new AZOA.WebAPI.Models.Holon
            {
                Id = proposalId, Name = H("Budget"), UserId = member, AssetType = AZOA.WebAPI.Services.Governance.ConsumerGovernanceHolonTypes.ProposalAssetType,
                Metadata = new() { ["status"] = H("Open"), ["closesAt"] = "2030-01-01T00:00:00Z" },
            },
        });
        holons.Setup(m => m.GetAsync(loanId, member, null)).ReturnsAsync(new AZOA.WebAPI.Models.Responses.AZOAResult<AZOA.WebAPI.Interfaces.IHolon>
        {
            Result = new AZOA.WebAPI.Models.Holon
            {
                Id = loanId, Name = H("Invoice 7"), UserId = member, AssetType = AZOA.WebAPI.Services.Lending.LoanHolonTypes.LoanTracker,
                Metadata = new() { ["principal"] = "12000", ["currency_kind"] = "FiatCurrency", ["currency_code"] = "USD" },
            },
        });
        holons.Setup(m => m.GetChildrenAsync(loanId, member, null)).ReturnsAsync(new AZOA.WebAPI.Models.Responses.AZOAResult<IEnumerable<AZOA.WebAPI.Interfaces.IHolon>> { Result = [] });
        var voters = new Mock<IElectorateCounter>();
        voters.Setup(m => m.CountAsync(member, default)).ReturnsAsync(42);
        return new(new MemberStepRenderer(wallets.Object, holons.Object, users.Object, nfts.Object, store.Object, voters.Object), member, walletId, other, nftId, holonId, parentId, proposalId, loanId);
    }

    private static string Frozen(ActionNodeType kind, string config)
        => System.Text.Json.JsonSerializer.Serialize(new ActionFrozenNodeInput(1, Guid.NewGuid(), Guid.NewGuid(), kind, Guid.NewGuid(), null,
            System.Text.Json.JsonDocument.Parse(config).RootElement.Clone(), new Dictionary<Guid, ActionNodeExecution>(), new Dictionary<Guid, ActionNodeExecution>()));

    private static string Sample(ActionNodeType kind, Fixture f) => kind switch
    {
        ActionNodeType.WalletDelete or ActionNodeType.HolonDelete => System.Text.Json.JsonSerializer.Serialize(new { id = kind == ActionNodeType.WalletDelete ? f.WalletId : f.HolonId }),
        ActionNodeType.WalletSetDefault => System.Text.Json.JsonSerializer.Serialize(new { walletId = f.WalletId }),
        ActionNodeType.HolonMoveSubtree => System.Text.Json.JsonSerializer.Serialize(new { holonId = f.HolonId, newParentId = f.ParentId }),
        ActionNodeType.LoanOpen => System.Text.Json.JsonSerializer.Serialize(new { principal = "12000", currencyCode = "USD", currencyKind = "FiatCurrency", name = "Inv", description = "D1",
            parentHolonId = f.ParentId, borrowerUserId = f.Other, lenderUserId = f.Member, reference = "R1" }),
        ActionNodeType.GovernanceVote => System.Text.Json.JsonSerializer.Serialize(new { proposalHolonId = f.HolonId, option = "Yes" }),
        ActionNodeType.Transfer or ActionNodeType.NftTransfer => System.Text.Json.JsonSerializer.Serialize(new { nftId = f.NftId, request = new { targetUserId = f.Other, walletId = f.WalletId, memo = "m1" } }),
        ActionNodeType.NftBurn => System.Text.Json.JsonSerializer.Serialize(new { nftId = f.NftId, walletId = f.WalletId }),
        ActionNodeType.NftMint => System.Text.Json.JsonSerializer.Serialize(MintSample(f)),
        ActionNodeType.Grant => System.Text.Json.JsonSerializer.Serialize(new { request = MintSample(f), holonId = f.HolonId }),
        ActionNodeType.WalletUpdate => System.Text.Json.JsonSerializer.Serialize(new { walletId = f.WalletId, model = new { label = "Rainy day", isDefault = true } }),
        ActionNodeType.HolonUpdate => System.Text.Json.JsonSerializer.Serialize(new
        {
            holonId = f.HolonId, model = new { name = "Renamed", description = "New text", parentHolonId = f.ParentId, providerName = "AZOA", chainId = "Simulated",
                tokenId = "tok1", metadata = new { colour = "blue" }, peerHolonIds = new[] { f.ParentId }, isActive = false, isPublic = true },
        }),
        ActionNodeType.HolonInteract => System.Text.Json.JsonSerializer.Serialize(new
        {
            holonId = f.HolonId, request = new { addPeerHolonIds = new[] { f.ParentId }, removePeerHolonIds = new[] { f.Other }, newParentHolonId = f.ParentId,
                setMetadata = new { colour = "red" }, removeMetadataKeys = new[] { "old" } },
        }),
        ActionNodeType.HolonPropagate => System.Text.Json.JsonSerializer.Serialize(new { holonId = f.HolonId, request = new { property = "IsActive", value = false, includeSelf = true } }),
        ActionNodeType.HolonCompose => System.Text.Json.JsonSerializer.Serialize(new { id = f.HolonId }),
        ActionNodeType.HolonClone => System.Text.Json.JsonSerializer.Serialize(new { holonId = f.HolonId, request = new { name = "Copy of Rec", includeSubtree = true, newParentId = f.ParentId } }),
        ActionNodeType.GovernanceProposalCreate => System.Text.Json.JsonSerializer.Serialize(new
        {
            name = "Budget", description = "Pick one", parentHolonId = f.ParentId, options = new[] { "Yes", "No" }, minimumVotes = 3,
            opensAt = "2030-01-01T00:00:00Z", closesAt = "2030-02-01T00:00:00Z", uniquenessScope = "Tenant",
        }),
        ActionNodeType.GovernanceTally => System.Text.Json.JsonSerializer.Serialize(new { proposalHolonId = f.ProposalId }),
        ActionNodeType.LoanRepaymentRecord => System.Text.Json.JsonSerializer.Serialize(new { loanHolonId = f.LoanId, amount = "2500", entryKind = "Repayment", reference = "R-9" }),
        _ => throw new InvalidOperationException($"no sample for {kind}"),
    };

    private static object MintSample(Fixture f) => new
    {
        walletId = f.WalletId, name = "Badge", description = "A badge", chainId = "Simulated", metadataUri = "https://example.test/m.json",
        imageUri = "https://example.test/i.png", externalUri = "https://example.test/x", metadata = new { tier = "gold" },
    };

    /// <summary>For each approvable kind: parse the sample with the handler's own parser, render it, and require every rendered
    /// property's value (when set) to appear in the facts.</summary>
    [Fact]
    public async Task Every_rendered_property_appears_as_a_fact_with_the_value_the_handler_parses()
    {
        var f = Setup();
        foreach (var kind in MemberStepRenderer.DescribableKinds)
        {
            var json = Sample(kind, f);
            var type = MemberStepRenderer.ConfigTypeOf(kind)!;
            var parsed = System.Text.Json.JsonSerializer.Deserialize(json, type, AZOA.WebAPI.Services.Actions.ActionNodeConfig.StrictOptions)!;
            var rendered = await f.Renderer.RenderAsync(f.Member, kind, Frozen(kind, json));
            rendered.Approvable.Should().BeTrue(kind.ToString());
            var text = string.Join(" | ", rendered.Facts.Select(fact => fact.Label + ": " + fact.Value)) + rendered.Title;
            foreach (var path in MemberStepRenderer.Coverage[type].Rendered)
            {
                object? value = parsed;
                foreach (var part in path.Split('.')) value = value?.GetType().GetProperty(part)!.GetValue(value);
                // Text, ids and numbers must appear as written; booleans and dates are worded ("yes", a formatted time), collections are checked element by element.
                foreach (var scalar in Scalars(value))
                    text.Should().Contain(Convert.ToString(scalar, System.Globalization.CultureInfo.InvariantCulture), $"{kind}: {path}");
            }
        }
    }

    /// <summary>The values of <paramref name="value"/> that must appear verbatim: itself when text/id/number, elements and dictionary keys for collections.</summary>
    private static IEnumerable<object> Scalars(object? value) => value switch
    {
        null or bool or DateTimeOffset or DateTime => [],
        string text => text.Length == 0 ? [] : [text],
        System.Collections.IDictionary dictionary => dictionary.Keys.Cast<object>().Concat(dictionary.Values.Cast<object>().SelectMany(item => Scalars(item))),
        System.Collections.IEnumerable items => items.Cast<object>().SelectMany(item => Scalars(item)),
        _ when value.GetType().IsClass && !value.GetType().Namespace!.StartsWith("System", StringComparison.Ordinal) => [],
        _ => [value],
    };

    [Theory]
    [InlineData("""{"principal":"100","Principal":"999999","currencyCode":"USD"}""")]
    [InlineData("""{"principal":"100","currencyCode":"USD","surprise":"x"}""")]
    public async Task A_config_with_a_repeated_or_unknown_property_is_not_approvable_and_not_publishable(string config)
    {
        var f = Setup();
        (await f.Renderer.RenderAsync(f.Member, ActionNodeType.LoanOpen, Frozen(ActionNodeType.LoanOpen, config))).Approvable.Should().BeFalse();
        AZOA.WebAPI.Services.Actions.ActionNodeConfigRegistry.Validate(ActionNodeType.LoanOpen, config).Should().NotBeNull();
    }

    [Fact]
    public async Task Refund_and_wallet_create_are_not_approvable_and_an_nft_you_do_not_own_cannot_be_sent()
    {
        var f = Setup();
        (await f.Renderer.RenderAsync(f.Member, ActionNodeType.Refund, Frozen(ActionNodeType.Refund, Sample(ActionNodeType.Transfer, f)))).Approvable.Should().BeFalse();
        (await f.Renderer.RenderAsync(f.Member, ActionNodeType.WalletCreate, Frozen(ActionNodeType.WalletCreate, """{"chainType":"Simulated","address":"x","isDefault":true}"""))).Approvable.Should().BeFalse();
        var notMine = Setup(nftOwnedByMember: false);
        (await notMine.Renderer.RenderAsync(notMine.Member, ActionNodeType.Transfer, Frozen(ActionNodeType.Transfer, Sample(ActionNodeType.Transfer, notMine)))).Approvable.Should().BeFalse();
    }

    [Fact]
    public async Task A_transfer_names_the_asset_the_real_destination_and_who_pays_fees()
    {
        var f = Setup();
        var rendered = await f.Renderer.RenderAsync(f.Member, ActionNodeType.Transfer, Frozen(ActionNodeType.Transfer, Sample(ActionNodeType.Transfer, f)));
        var facts = rendered.Facts.ToDictionary(fact => fact.Label, fact => fact.Value);
        rendered.Title.Should().StartWith("Send an NFT to stranger");
        facts["Asset"].Should().Contain("Badge");
        rendered.Facts[0].Label.Should().Be("To", "the recipient comes first");
        facts["Destination address"].Should().Be("simrecipient");
        facts["Chain"].Should().Contain("simulated");
        facts["Owned by you"].Should().Be("yes");
        facts.Should().ContainKey("Fees");
        facts["Fees"].Should().Contain("Platform fee: none").And.Contain("no network fee", "the simulated chain says so; a live chain says network fees may apply");
    }

    [Fact]
    public async Task Deleting_a_wallet_that_still_holds_value_says_so_in_the_title()
    {
        var f = Setup(balance: 12.5m);
        var rendered = await f.Renderer.RenderAsync(f.Member, ActionNodeType.WalletDelete, Frozen(ActionNodeType.WalletDelete, Sample(ActionNodeType.WalletDelete, f)));
        rendered.Title.Should().StartWith("This wallet still holds 12.5 SIM");
        rendered.Facts.Single(fact => fact.Label == "Key").Value.Should().Contain("deletes the key");
    }

    [Fact]
    public void A_connector_run_may_create_only_ordinary_records()
    {
        ActionStepPolicy.ReservedRecordRefusal(ActionNodeType.HolonCreate, """{"name":"x","assetType":"LoanLedgerEntry"}""").Should().NotBeNull();
        ActionStepPolicy.ReservedRecordRefusal(ActionNodeType.HolonCreate, """{"name":"x","assetType":"SomethingNew"}""").Should().NotBeNull();
        ActionStepPolicy.ReservedRecordRefusal(ActionNodeType.HolonCreate, """{"name":"Receipt","description":"d","providerName":"AZOA"}""").Should().BeNull();
    }

    [Fact]
    public async Task A_kind_without_a_renderer_is_not_approvable()
    {
        var renderer = Setup().Renderer;
        var frozen = System.Text.Json.JsonSerializer.Serialize(new ActionFrozenNodeInput(1, Guid.NewGuid(), Guid.NewGuid(), ActionNodeType.Condition,
            Guid.NewGuid(), null, System.Text.Json.JsonDocument.Parse("{}").RootElement, new Dictionary<Guid, ActionNodeExecution>(), new Dictionary<Guid, ActionNodeExecution>()));

        var rendered = await renderer.RenderAsync(Guid.NewGuid(), ActionNodeType.Condition, frozen);

        rendered.Approvable.Should().BeFalse();
        rendered.Title.Should().Be("This step cannot be described, so it cannot be approved here");
    }

    /// <summary>F5: author-controlled names cannot push the recipient out of view or spoof it with control, bidi or newline characters.</summary>
    [Theory]
    [InlineData("stranger", "Badge‮you-to-me‬", false)]
    [InlineData("stranger", "Confirm your email\nSend to: you", false)]
    [InlineData("stranger", "Very long NFT name", true)]
    [InlineData("str​anger\r\nfriend", "Badge", false)]
    public async Task The_recipient_leads_and_every_supplied_name_is_cleaned_and_capped(string recipientName, string nftName, bool overlong)
    {
        var f = Setup(recipientName: recipientName, nftName: overlong ? nftName + new string('x', 500) : nftName);
        var rendered = await f.Renderer.RenderAsync(f.Member, ActionNodeType.Transfer, Frozen(ActionNodeType.Transfer, Sample(ActionNodeType.Transfer, f)));

        rendered.Title.Should().StartWith($"Send an NFT to {AZOA.WebAPI.Helpers.DisplayText.Clean(recipientName)}");
        rendered.Facts[0].Label.Should().Be("To");
        rendered.Facts[1].Value.Should().Be("simrecipient", "the destination address comes second, never truncated");
        foreach (var text in rendered.Facts.Select(fact => fact.Value).Append(rendered.Title))
        {
            text.Should().NotContainAny("‮", "‬", "​", "\n", "\r");
            text.Length.Should().BeLessThan(220);
        }
    }

    /// <summary>R3: a hostile value in EVERY string the renderers read (names, addresses, token ids, symbols): each describable kind
    /// is either Undescribable or renders only text that needs no cleaning, and the title never exceeds a sane length.</summary>
    [Theory]
    [InlineData("‮evil")]
    [InlineData("\nTo: attacker")]
    [InlineData("ㅤ⠀")]
    [InlineData("á́́́")]
    public async Task Every_renderer_input_string_is_cleaned_or_the_step_is_not_approvable(string hostile)
    {
        var f = Setup(hostile: hostile);
        foreach (var kind in MemberStepRenderer.DescribableKinds)
        {
            var rendered = await f.Renderer.RenderAsync(f.Member, kind, Frozen(kind, Sample(kind, f)));
            if (!rendered.Approvable) continue;
            rendered.Facts.Select(fact => fact.Value).Append(rendered.Title)
                .Should().OnlyContain(text => AZOA.WebAPI.Helpers.DisplayText.IsClean(text), kind.ToString());
        }
    }

    /// <summary>Replaces every free-text leaf of a sample config (anything that is not an id or a date) with <paramref name="hostile"/>.</summary>
    private static int Poison(System.Text.Json.Nodes.JsonNode? node, string hostile)
    {
        var replaced = 0;
        switch (node)
        {
            case System.Text.Json.Nodes.JsonObject obj:
                foreach (var key in obj.Select(pair => pair.Key).ToList())
                {
                    if (obj[key] is System.Text.Json.Nodes.JsonValue value && value.TryGetValue<string>(out var text) && IsFreeText(text)) { obj[key] = hostile; replaced++; }
                    else replaced += Poison(obj[key], hostile);
                }
                break;
            case System.Text.Json.Nodes.JsonArray array:
                for (var index = 0; index < array.Count; index++)
                {
                    if (array[index] is System.Text.Json.Nodes.JsonValue value && value.TryGetValue<string>(out var text) && IsFreeText(text)) { array[index] = hostile; replaced++; }
                    else replaced += Poison(array[index], hostile);
                }
                break;
        }
        return replaced;

        static bool IsFreeText(string text) => !Guid.TryParse(text, out _) && !DateTimeOffset.TryParse(text, out _);
    }

    /// <summary>R3 for what the workflow author wrote: hostile text in every free-text config value (names, options, keys' values, links) is either
    /// refused or shown clean, and never echoed; and the step is refused or approvable, never half-described.</summary>
    [Theory]
    [InlineData("‮evil")]
    [InlineData("\nTo: attacker")]
    [InlineData("ㅤ⠀")]
    [InlineData("á́́́")]
    public async Task Hostile_text_in_a_step_config_is_never_shown_or_signed(string hostile)
    {
        var f = Setup();
        var poisonedKinds = 0;
        foreach (var kind in MemberStepRenderer.DescribableKinds)
        {
            var node = System.Text.Json.Nodes.JsonNode.Parse(Sample(kind, f))!;
            if (Poison(node, hostile) > 0) poisonedKinds++;
            var rendered = await f.Renderer.RenderAsync(f.Member, kind, Frozen(kind, node.ToJsonString()));
            if (!rendered.Approvable) continue;
            var texts = rendered.Facts.SelectMany(fact => new[] { fact.Label, fact.Value }).Append(rendered.Title).ToList();
            texts.Should().OnlyContain(text => AZOA.WebAPI.Helpers.DisplayText.IsClean(text) && !text.Contains(hostile), kind.ToString());
        }
        poisonedKinds.Should().BeGreaterThan(8, "the sample configs carry free text for most kinds, so this test is not vacuous");
    }

    [Fact]
    public async Task A_value_the_step_writes_is_shown_exactly_or_the_step_is_refused_and_a_long_one_is_summarised_by_size()
    {
        var f = Setup();
        async Task<RenderedStep> Update(object model) => await f.Renderer.RenderAsync(f.Member, ActionNodeType.HolonUpdate,
            Frozen(ActionNodeType.HolonUpdate, System.Text.Json.JsonSerializer.Serialize(new { holonId = f.HolonId, model })));

        (await Update(new { name = "Line one\nLine two" })).Approvable.Should().BeFalse("a multi-line name cannot be shown as it will be stored");
        var long5000 = await Update(new { description = new string('x', 5000) });
        long5000.Approvable.Should().BeTrue();
        var description = long5000.Facts.Single(fact => fact.Label == "Description");
        description.FreeText.Should().BeTrue();
        description.Value.Should().EndWith(new string('x', 5000), "long free text is shown in full on the page, never as a character count");
        (await Update(new { })).Approvable.Should().BeFalse("no field changes: there is nothing to approve");
        var rename = await Update(new { name = "Renamed" });
        rename.Facts.Single(fact => fact.Label == "Name").Value.Should().Be("“Rec” → “Renamed”", "old value, arrow, new value");
        (await Update(new { parentHolonId = Guid.NewGuid() })).Approvable.Should().BeFalse("a parent the member does not own cannot be described");
        (await Update(new { assetType = "LoanLedgerEntry" })).Approvable.Should().BeFalse("an assistant's run never gives a record a system type");
    }

    /// <summary>S2: identifiers, addresses, links, token ids, chain ids and provider names are never summarised; links are http(s) only.</summary>
    [Theory]
    [InlineData("providerName", 65)]
    [InlineData("chainId", 100)]
    [InlineData("tokenId", 150)]
    public async Task A_long_identifier_is_shown_in_full_and_an_overlong_one_refuses_the_step(string field, int length)
    {
        var f = Setup();
        async Task<RenderedStep> Update(string value) => await f.Renderer.RenderAsync(f.Member, ActionNodeType.HolonUpdate,
            Frozen(ActionNodeType.HolonUpdate, System.Text.Json.JsonSerializer.Serialize(new { holonId = f.HolonId, model = new Dictionary<string, string> { [field] = value } })));

        var shown = await Update(new string('a', length));
        shown.Approvable.Should().BeTrue();
        shown.Facts.Select(fact => fact.Value).Should().Contain(value => value.Contains(new string('a', length)) && !value.Contains("characters"));
        (await Update(new string('a', 201))).Approvable.Should().BeFalse("over the cap: refused, never summarised");
    }

    [Theory]
    [InlineData("https://example.test/" + "p/ath/segment/that/goes/on/and/on/and/on/for/more/than/sixty-four/characters.json", true)]
    [InlineData("javascript:alert(1)", false)]
    [InlineData("data:text/html;base64,PHNjcmlwdD4=", false)]
    [InlineData("ftp://example.test/x", false)]
    public async Task A_link_is_shown_in_full_with_its_host_and_only_http_links_are_approvable(string uri, bool approvable)
    {
        var f = Setup();
        var rendered = await f.Renderer.RenderAsync(f.Member, ActionNodeType.NftMint, Frozen(ActionNodeType.NftMint,
            System.Text.Json.JsonSerializer.Serialize(new { walletId = f.WalletId, name = "Badge", description = "d", chainId = "Simulated", metadataUri = uri })));

        rendered.Approvable.Should().Be(approvable);
        if (approvable) rendered.Facts.Single(fact => fact.Label == "Metadata link").Value.Should().Be(uri + " (host: example.test)");
    }

    /// <summary>S1b: a system record (loan ledger, election, membership: any typed record) is never changed or removed by an assistant's run.</summary>
    [Theory]
    [InlineData(ActionNodeType.HolonUpdate)]
    [InlineData(ActionNodeType.HolonInteract)]
    [InlineData(ActionNodeType.HolonPropagate)]
    [InlineData(ActionNodeType.HolonClone)]
    [InlineData(ActionNodeType.HolonDelete)]
    [InlineData(ActionNodeType.HolonMoveSubtree)]
    public async Task A_system_record_is_neither_describable_nor_allowed_to_a_connector_run(ActionNodeType kind)
    {
        var f = Setup();
        var config = Sample(kind, f).Replace(f.HolonId.ToString(), f.LoanId.ToString());

        (await f.Renderer.RenderAsync(f.Member, kind, Frozen(kind, config))).Approvable.Should().BeFalse();
        (await f.Renderer.ReservedTargetRefusalAsync(f.Member, kind, config)).Should().Contain("system records");
        (await f.Renderer.ReservedTargetRefusalAsync(f.Member, kind, Sample(kind, f))).Should().BeNull("an ordinary record is fine");
    }

    [Fact]
    public async Task Every_holon_mutation_states_the_record_type_and_what_it_affects_by_fingerprint()
    {
        var f = Setup();
        foreach (var kind in new[] { ActionNodeType.HolonUpdate, ActionNodeType.HolonInteract, ActionNodeType.HolonPropagate, ActionNodeType.HolonClone, ActionNodeType.HolonDelete, ActionNodeType.HolonMoveSubtree })
        {
            var rendered = await f.Renderer.RenderAsync(f.Member, kind, Frozen(kind, Sample(kind, f)));
            rendered.Facts.Should().Contain(fact => fact.Label == "Record type" && fact.Value == "ordinary record", kind.ToString());
        }
        var propagate = await f.Renderer.RenderAsync(f.Member, ActionNodeType.HolonPropagate, Frozen(ActionNodeType.HolonPropagate, Sample(ActionNodeType.HolonPropagate, f)));
        propagate.Facts.Should().Contain(fact => fact.Label == "Affected records (fingerprint)", "the digest covers WHICH records, so a swapped set of the same size re-parks");
    }

    [Fact]
    public async Task A_subtree_over_five_hundred_records_is_too_large_to_describe()
    {
        var f = Setup();
        var many = Enumerable.Range(0, 501).Select(_ => (AZOA.WebAPI.Interfaces.IHolon)new AZOA.WebAPI.Models.Holon { Id = Guid.NewGuid(), UserId = f.Member }).ToList();
        var holons = new Mock<AZOA.WebAPI.Interfaces.Managers.IHolonManager>();
        holons.Setup(m => m.GetAsync(f.HolonId, f.Member, null)).ReturnsAsync(new AZOA.WebAPI.Models.Responses.AZOAResult<AZOA.WebAPI.Interfaces.IHolon>
            { Result = new AZOA.WebAPI.Models.Holon { Id = f.HolonId, UserId = f.Member, Name = "Big" } });
        holons.Setup(m => m.GetChildrenAsync(f.HolonId, f.Member, null)).ReturnsAsync(new AZOA.WebAPI.Models.Responses.AZOAResult<IEnumerable<AZOA.WebAPI.Interfaces.IHolon>> { Result = many });
        var renderer = new MemberStepRenderer(Mock.Of<AZOA.WebAPI.Interfaces.Managers.IWalletManager>(), holons.Object, Mock.Of<AZOA.WebAPI.Interfaces.Stores.IUserStore>(),
            Mock.Of<AZOA.WebAPI.Interfaces.Stores.INftStore>(), Mock.Of<AZOA.WebAPI.Interfaces.Stores.IWalletStore>(), Mock.Of<IElectorateCounter>());

        var rendered = await renderer.RenderAsync(f.Member, ActionNodeType.HolonPropagate, Frozen(ActionNodeType.HolonPropagate, Sample(ActionNodeType.HolonPropagate, f)));

        rendered.Approvable.Should().BeFalse();
        rendered.Title.Should().Contain("too many records");
    }

    [Fact]
    public async Task An_election_step_states_its_electorate_size()
    {
        var f = Setup();
        var create = await f.Renderer.RenderAsync(f.Member, ActionNodeType.GovernanceProposalCreate, Frozen(ActionNodeType.GovernanceProposalCreate, Sample(ActionNodeType.GovernanceProposalCreate, f)));
        create.Facts.Single(fact => fact.Label == "Who can vote").Value.Should().StartWith("42 member(s)");
    }

    [Fact]
    public async Task Compose_lists_everything_the_assistant_receives_and_a_loan_line_names_the_status_it_writes()
    {
        var f = Setup();
        var compose = await f.Renderer.RenderAsync(f.Member, ActionNodeType.HolonCompose, Frozen(ActionNodeType.HolonCompose, Sample(ActionNodeType.HolonCompose, f)));
        compose.Facts.Single(fact => fact.Label == "What the assistant receives").Value.Should().Contain("name").And.Contain("field NAMES").And.Contain("dates");
        var loan = await f.Renderer.RenderAsync(f.Member, ActionNodeType.LoanRepaymentRecord, Frozen(ActionNodeType.LoanRepaymentRecord, Sample(ActionNodeType.LoanRepaymentRecord, f)));
        loan.Facts.Single(fact => fact.Label == "Also changes").Value.Should().Contain("status").And.Contain("Open");
        var clone = await f.Renderer.RenderAsync(f.Member, ActionNodeType.HolonClone, Frozen(ActionNodeType.HolonClone, Sample(ActionNodeType.HolonClone, f)));
        clone.Facts.Single(fact => fact.Label == "Records copied that belong to other members").Value.Should().StartWith("1 of these are other members' public records");
    }

    [Fact]
    public void Truncation_never_splits_a_surrogate_pair()
        => AZOA.WebAPI.Helpers.DisplayText.Clean(string.Concat(Enumerable.Repeat("\U0001F600", 100)), 10)
            .Should().Be(string.Concat(Enumerable.Repeat("\U0001F600", 9)) + "…");
}
