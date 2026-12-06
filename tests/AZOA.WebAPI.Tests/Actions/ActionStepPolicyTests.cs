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

        unaccounted.Should().BeEmpty("a member step kind needs a renderer built from its own handler inputs, or must be declared not approvable here");
        MemberStepRenderer.DescribableKinds.Intersect(MemberStepRenderer.NotApprovableHere).Should().BeEmpty();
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
            var type = AZOA.WebAPI.Services.Actions.ActionNodeConfigRegistry.GetConfigType(kind);
            type.Should().NotBeNull($"{kind} is approvable, so its config type must be registered");
            MemberStepRenderer.Coverage.Should().ContainKey(type!, $"{kind} is approvable, so its config type needs a coverage entry");
        }
        foreach (var (type, (rendered, irrelevant)) in MemberStepRenderer.Coverage)
            Paths(type).Should().BeEquivalentTo(rendered.Concat(irrelevant).Distinct().Where(path => !path.EndsWith(".FeeAuthorization", StringComparison.Ordinal))
                .Concat(Paths(type).Where(path => path.StartsWith("Request.FeeAuthorization.", StringComparison.Ordinal))),
                $"every property of {type.Name} must be rendered or declared not to affect the action");
    }

    private sealed record Fixture(MemberStepRenderer Renderer, Guid Member, Guid WalletId, Guid Other, Guid NftId, Guid HolonId, Guid ParentId);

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
        holons.Setup(m => m.GetDescendantsAsync(holonId, member, null)).ReturnsAsync(new AZOA.WebAPI.Models.Responses.AZOAResult<IEnumerable<AZOA.WebAPI.Interfaces.IHolon>> { Result = [new AZOA.WebAPI.Models.Holon(), new AZOA.WebAPI.Models.Holon()] });
        return new(new MemberStepRenderer(wallets.Object, holons.Object, users.Object, nfts.Object, store.Object), member, walletId, other, nftId, holonId, parentId);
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
        ActionNodeType.Transfer => System.Text.Json.JsonSerializer.Serialize(new { nftId = f.NftId, request = new { targetUserId = f.Other, walletId = f.WalletId, memo = "m1" } }),
        _ => throw new InvalidOperationException($"no sample for {kind}"),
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
            var type = AZOA.WebAPI.Services.Actions.ActionNodeConfigRegistry.GetConfigType(kind)!;
            var parsed = System.Text.Json.JsonSerializer.Deserialize(json, type, AZOA.WebAPI.Services.Actions.ActionNodeConfig.StrictOptions)!;
            var rendered = await f.Renderer.RenderAsync(f.Member, kind, Frozen(kind, json));
            rendered.Approvable.Should().BeTrue(kind.ToString());
            var text = string.Join(" | ", rendered.Facts.Select(fact => fact.Value)) + rendered.Title;
            foreach (var path in MemberStepRenderer.Coverage[type].Rendered)
            {
                object? value = parsed;
                foreach (var part in path.Split('.')) value = value?.GetType().GetProperty(part)!.GetValue(value);
                if (value is null) continue;
                text.Should().Contain(Convert.ToString(value, System.Globalization.CultureInfo.InvariantCulture), $"{kind}: {path}");
            }
        }
    }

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
        facts.Should().ContainKey("Fees paid by");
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

    [Fact]
    public void Truncation_never_splits_a_surrogate_pair()
        => AZOA.WebAPI.Helpers.DisplayText.Clean(string.Concat(Enumerable.Repeat("\U0001F600", 100)), 10)
            .Should().Be(string.Concat(Enumerable.Repeat("\U0001F600", 9)) + "…");
}
