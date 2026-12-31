// SPDX-License-Identifier: UNLICENSED

using AZOA.WebAPI.Interfaces;
using AZOA.WebAPI.Interfaces.Stores;
using AZOA.WebAPI.Models;
using AZOA.WebAPI.Models.Actions;
using AZOA.WebAPI.Models.Requests;
using AZOA.WebAPI.Models.Responses;
using AZOA.WebAPI.Persistence.SurrealDb.Models.Commerce;
using AZOA.WebAPI.Services.Actions;
using AZOA.WebAPI.Services.Admin;
using AZOA.WebAPI.Services.Commerce;
using AZOA.WebAPI.Services.Commerce.Holons;
using AZOA.WebAPI.Services.Commerce.Ownership;
using AZOA.WebAPI.Services.Commerce.Webhooks;
using AZOA.WebAPI.Tests.Commerce.Money;
using FluentAssertions;
using Moq;
using SurrealForge.Client.Query;

namespace AZOA.WebAPI.Tests.Commerce.Holons;

public sealed class CommerceHolonTests
{
    private static readonly DateTimeOffset FixedNow = new(2026, 12, 31, 12, 0, 0, TimeSpan.Zero);

    // ── CommerceHolonTypes ──────────────────────────────────────────────────

    [Theory]
    [InlineData(CommerceHolonTypes.Broker, true)]
    [InlineData(CommerceHolonTypes.SubProduct, true)]
    [InlineData(CommerceHolonTypes.Payee, true)]
    [InlineData(CommerceHolonTypes.EscrowHold, true)]
    [InlineData(CommerceHolonTypes.Subscription, true)]
    [InlineData("commerceCustom", true)]
    [InlineData("COMMERCE_FUTURE", true)]
    [InlineData("  CommerceSpace  ", true)]
    [InlineData("NFT", false)]
    [InlineData("GovernanceProposal", false)]
    [InlineData(null, false)]
    [InlineData("", false)]
    public void IsCommerceHolonType_matches_prefix_case_insensitively(string? assetType, bool expected)
    {
        CommerceHolonTypes.IsCommerceHolonType(assetType).Should().Be(expected);
    }

    // ── CommerceHolonStoreGuard ─────────────────────────────────────────────

    [Fact]
    public async Task Guard_blocks_unauthorized_create_update_delete_and_transfer_of_commerce_holons()
    {
        var inner = new InMemoryHolonStore();
        var guard = new CommerceHolonStoreGuard(inner);

        var commerceId = Guid.NewGuid();
        var create = await guard.UpsertAsync(new Holon
        {
            Id = commerceId,
            Name = "Unauthorized Broker",
            AssetType = CommerceHolonTypes.Broker,
        });
        create.IsError.Should().BeTrue();
        create.Message.Should().Be(CommerceHolonStoreGuard.RefusalMessage);

        // Seed directly inside scope.
        using (CommerceHolonWriteScope.Enter())
        {
            var seeded = await guard.UpsertAsync(new Holon
            {
                Id = commerceId,
                Name = "Protected Broker",
                AssetType = CommerceHolonTypes.Broker,
            });
            seeded.IsError.Should().BeFalse();
        }

        // Update as same type blocked.
        (await guard.UpsertAsync(new Holon
        {
            Id = commerceId,
            Name = "Tampered",
            AssetType = CommerceHolonTypes.Broker,
        })).IsError.Should().BeTrue();

        // Type-swap from Commerce* to normal holon blocked.
        (await guard.UpsertAsync(new Holon
        {
            Id = commerceId,
            Name = "Downgraded",
            AssetType = "NFT",
        })).IsError.Should().BeTrue();

        // Delete blocked.
        (await guard.DeleteAsync(commerceId)).IsError.Should().BeTrue();

        // Transfer reservation methods all blocked.
        var userA = Guid.NewGuid();
        var userB = Guid.NewGuid();
        (await guard.TryReserveNftTransferAsync(commerceId, userA, userB, "settle-1")).IsError.Should().BeTrue();
        (await guard.FinalizeReservedNftTransferAsync(commerceId, userA, userB, "settle-1")).IsError.Should().BeTrue();
        (await guard.ReleaseNftTransferReservationAsync(commerceId, userA, "settle-1")).IsError.Should().BeTrue();

        // Verify original record is untouched.
        var read = await guard.GetByIdAsync(commerceId);
        read.IsError.Should().BeFalse();
        read.Result!.Name.Should().Be("Protected Broker");
        read.Result.AssetType.Should().Be(CommerceHolonTypes.Broker);
    }

    [Fact]
    public async Task Guard_blocks_swapping_non_commerce_holon_into_commerce_type()
    {
        var inner = new InMemoryHolonStore();
        var guard = new CommerceHolonStoreGuard(inner);

        var id = Guid.NewGuid();
        var create = await guard.UpsertAsync(new Holon { Id = id, Name = "Normal", AssetType = "NFT" });
        create.IsError.Should().BeFalse();

        var swap = await guard.UpsertAsync(new Holon { Id = id, Name = "Disguised", AssetType = CommerceHolonTypes.SubProduct });
        swap.IsError.Should().BeTrue();
        swap.Message.Should().Be(CommerceHolonStoreGuard.RefusalMessage);

        (await guard.GetByIdAsync(id)).Result!.AssetType.Should().Be("NFT");
    }

    [Fact]
    public async Task Guard_passes_through_non_commerce_holons_and_allows_nested_scopes()
    {
        var inner = new InMemoryHolonStore();
        var guard = new CommerceHolonStoreGuard(inner);

        var normalId = Guid.NewGuid();
        (await guard.UpsertAsync(new Holon { Id = normalId, Name = "Normal", AssetType = "Note" })).IsError.Should().BeFalse();
        (await guard.QueryAsync()).Result.Should().ContainSingle(h => h.Id == normalId);
        (await guard.TryReserveNftTransferAsync(normalId, Guid.NewGuid(), Guid.NewGuid(), "k1")).IsError.Should().BeFalse();
        (await guard.FinalizeReservedNftTransferAsync(normalId, Guid.NewGuid(), Guid.NewGuid(), "k1")).IsError.Should().BeFalse();
        (await guard.ReleaseNftTransferReservationAsync(normalId, Guid.NewGuid(), "k1")).IsError.Should().BeFalse();
        (await guard.DeleteAsync(normalId)).IsError.Should().BeFalse();

        using (var outer = CommerceHolonWriteScope.Enter())
        {
            CommerceHolonWriteScope.IsActive.Should().BeTrue();
            using (var nested = CommerceHolonWriteScope.Enter())
            {
                CommerceHolonWriteScope.IsActive.Should().BeTrue();
                nested.Dispose();
                nested.Dispose(); // idempotent
            }
            CommerceHolonWriteScope.IsActive.Should().BeTrue();
            outer.Dispose();
        }
        CommerceHolonWriteScope.IsActive.Should().BeFalse();
    }

    [Fact]
    public async Task Guard_fails_closed_when_inner_read_returns_unexpected_error()
    {
        var inner = new Mock<IHolonStore>(MockBehavior.Strict);
        var id = Guid.NewGuid();
        inner.Setup(s => s.GetByIdAsync(id, It.IsAny<CancellationToken>()))
            .ReturnsAsync(AZOAResult<IHolon>.Failure("Database unavailable."));

        var guard = new CommerceHolonStoreGuard(inner.Object);
        var result = await guard.UpsertAsync(new Holon { Id = id, Name = "X", AssetType = "Note" });

        result.IsError.Should().BeTrue();
        result.Message.Should().Be("Database unavailable.");
        inner.Verify(s => s.UpsertAsync(It.IsAny<IHolon>(), It.IsAny<CancellationToken>()), Times.Never);

        var delete = await guard.DeleteAsync(id);
        delete.IsError.Should().BeTrue();
        delete.Message.Should().Be("Database unavailable.");
        inner.Verify(s => s.DeleteAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    // ── CommerceHolonProjector ──────────────────────────────────────────────

    [Fact]
    public async Task Projector_idempotently_projects_full_tree_links_edges_and_merges_payee_peers()
    {
        var rawHolons = new InMemoryHolonStore();
        var guardedHolons = new CommerceHolonStoreGuard(rawHolons);
        var moneyStore = new InMemoryCommerceMoneyStore();
        var relations = new RecordingRelationWriter();
        var projector = new CommerceHolonProjector(guardedHolons, moneyStore, relations, new FixedTimeProvider(FixedNow));

        // 1. Broker root
        var broker = await projector.ProjectBrokerAsync(new CommerceBrokerProjection(
            BrokerId: "brk_test",
            Environment: "test",
            StripeAccountId: "acct_broker_1",
            DisplayName: "Platform Broker"));
        broker.HolonType.Should().Be(CommerceHolonTypes.Broker);
        broker.ParentHolonId.Should().BeNull();

        // 2. Two sub-products under broker
        var sp1 = await projector.ProjectSubProductAsync(new CommerceSubProductProjection(
            BrokerId: "brk_test", SubProductId: "sp_1", Environment: "test", Slug: "shop-one", LifecycleState: "live"));
        var sp2 = await projector.ProjectSubProductAsync(new CommerceSubProductProjection(
            BrokerId: "brk_test", SubProductId: "sp_2", Environment: "test", Slug: "shop-two", LifecycleState: "test"));

        sp1.ParentHolonId.Should().Be(broker.HolonId);
        sp2.ParentHolonId.Should().Be(broker.HolonId);

        // 3. Payee in broker mode linked to sp_1 then sp_2 -> PeerHolonIds merged!
        var payeeFirst = await projector.ProjectPayeeAsync(new CommercePayeeProjection(
            BrokerId: "brk_test",
            PayeeId: "payee_1",
            Environment: "test",
            SubProductId: "sp_1",
            Subject: "user_1",
            Kind: "seller",
            Status: "active",
            ConnectedAccountId: "acct_seller_1",
            HangUnderSubProduct: false));
        payeeFirst.ParentHolonId.Should().Be(broker.HolonId);

        var payeeSecond = await projector.ProjectPayeeAsync(new CommercePayeeProjection(
            BrokerId: "brk_test",
            PayeeId: "payee_1",
            Environment: "test",
            SubProductId: "sp_2",
            Subject: "user_1",
            Kind: "seller",
            Status: "active",
            ConnectedAccountId: "acct_seller_1",
            HangUnderSubProduct: false));
        payeeSecond.HolonId.Should().Be(payeeFirst.HolonId);

        var payeeHolon = rawHolons.Items[payeeFirst.HolonId];
        payeeHolon.PeerHolonIds.Should().BeEquivalentTo([sp1.HolonId, sp2.HolonId]);
        payeeHolon.UserId.Should().Be(NodeOperatorIdentity.UserId);
        payeeHolon.IsPublic.Should().BeFalse();

        // 4. Payee in own-keys mode hangs under sub-product
        var ownKeysPayee = await projector.ProjectPayeeAsync(new CommercePayeeProjection(
            BrokerId: "brk_test",
            PayeeId: "payee_own",
            Environment: "test",
            SubProductId: "sp_1",
            HangUnderSubProduct: true));
        ownKeysPayee.ParentHolonId.Should().Be(sp1.HolonId);

        // 5. Escrow hold under sp_1 linked to payee_1
        var hold = await projector.ProjectEscrowHoldAsync(new CommerceEscrowHoldProjection(
            BrokerId: "brk_test",
            SubProductId: "sp_1",
            Environment: "test",
            HoldId: "hold_1",
            PaymentIntentId: "pi_hold_1",
            ExternalReferenceId: "ext_hold_1",
            AmountMinor: 5000,
            Currency: "USD",
            Status: "requires_capture",
            PayeeId: "payee_1"));
        hold.ParentHolonId.Should().Be(sp1.HolonId);
        rawHolons.Items[hold.HolonId].PeerHolonIds.Should().Contain(payeeFirst.HolonId);

        // 6. Subscription under sp_1 linked to payee_1
        var sub = await projector.ProjectSubscriptionAsync(new CommerceSubscriptionProjection(
            BrokerId: "brk_test",
            SubProductId: "sp_1",
            Environment: "test",
            SubscriptionId: "sub_1",
            ExternalReferenceId: "ext_sub_1",
            AmountMinor: 1999,
            Currency: "USD",
            Status: "active",
            StripeSubscriptionId: "sub_stripe_1",
            StripeCheckoutSessionId: "cs_sub_1",
            PayeeId: "payee_1"));
        sub.ParentHolonId.Should().Be(sp1.HolonId);
        rawHolons.Items[sub.HolonId].PeerHolonIds.Should().Contain(payeeFirst.HolonId);

        // 7. Re-projecting creates zero duplicate links and zero duplicate edges.
        var linkCountBefore = moneyStore.HolonLinks.Count;
        var edgeCountBefore = relations.Edges.Count;

        var holdReplay = await projector.ProjectEscrowHoldAsync(new CommerceEscrowHoldProjection(
            BrokerId: "brk_test",
            SubProductId: "sp_1",
            Environment: "test",
            HoldId: "hold_1",
            PaymentIntentId: "pi_hold_1",
            ExternalReferenceId: "ext_hold_1",
            AmountMinor: 5000,
            Currency: "USD",
            Status: "captured",
            PayeeId: "payee_1",
            CapturedMinor: 5000));

        holdReplay.HolonId.Should().Be(hold.HolonId);
        moneyStore.HolonLinks.Count.Should().Be(linkCountBefore);
        relations.Edges.Count.Should().Be(edgeCountBefore);
        rawHolons.Items[hold.HolonId].Metadata["status"].Should().Be("captured");

        // Verify relation edges exist with expected kinds.
        relations.Edges.Should().Contain((broker.HolonId, sp1.HolonId, CommerceHolonTypes.RelationKinds.ParentOf));
        relations.Edges.Should().Contain((broker.HolonId, payeeFirst.HolonId, CommerceHolonTypes.RelationKinds.ParentOf));
        relations.Edges.Should().Contain((payeeFirst.HolonId, sp1.HolonId, CommerceHolonTypes.RelationKinds.PeerOf));
        relations.Edges.Should().Contain((payeeFirst.HolonId, sp2.HolonId, CommerceHolonTypes.RelationKinds.PeerOf));
        relations.Edges.Should().Contain((sp1.HolonId, ownKeysPayee.HolonId, CommerceHolonTypes.RelationKinds.ParentOf));
        relations.Edges.Should().Contain((sp1.HolonId, hold.HolonId, CommerceHolonTypes.RelationKinds.ParentOf));
        relations.Edges.Should().Contain((hold.HolonId, payeeFirst.HolonId, CommerceHolonTypes.RelationKinds.HoldForPayee));
        relations.Edges.Should().Contain((sp1.HolonId, sub.HolonId, CommerceHolonTypes.RelationKinds.ParentOf));
        relations.Edges.Should().Contain((sub.HolonId, payeeFirst.HolonId, CommerceHolonTypes.RelationKinds.SubscriptionForPayee));

        // Verify no secret-like keys ever appear in projected metadata.
        foreach (var h in rawHolons.Items.Values)
        {
            h.UserId.Should().Be(NodeOperatorIdentity.UserId);
            h.IsPublic.Should().BeFalse();
            h.Metadata.Keys.Should().NotContain(k =>
                k.Contains("secret", StringComparison.OrdinalIgnoreCase)
                || k.Contains("token", StringComparison.OrdinalIgnoreCase)
                || k.Contains("password", StringComparison.OrdinalIgnoreCase));
        }

        // Write scope is properly released after projection.
        CommerceHolonWriteScope.IsActive.Should().BeFalse();
    }

    // ── ActionLocalHolonOverlay ─────────────────────────────────────────────

    [Fact]
    public async Task ActionLocalHolonOverlay_rejects_commerce_holons_and_allows_normal_holons()
    {
        var normal = new Holon { Id = Guid.NewGuid(), UserId = Guid.NewGuid(), Name = "Normal", AssetType = "Note" };
        var commerce = new Holon { Id = Guid.NewGuid(), UserId = NodeOperatorIdentity.UserId, Name = "Sub", AssetType = CommerceHolonTypes.SubProduct };

        var source = new Mock<IHolonStore>(MockBehavior.Strict);
        source.Setup(s => s.GetByIdAsync(normal.Id, It.IsAny<CancellationToken>()))
            .ReturnsAsync(AZOAResult<IHolon>.Success(normal));
        source.Setup(s => s.GetByIdAsync(commerce.Id, It.IsAny<CancellationToken>()))
            .ReturnsAsync(AZOAResult<IHolon>.Success(commerce));

        var normalPlan = new ActionLocalMutationPlan();
        var normalOverlay = new ActionLocalHolonOverlay(source.Object, normalPlan);
        (await normalOverlay.GetByIdAsync(normal.Id)).IsError.Should().BeFalse();
        normalPlan.IsWithinBounds().Should().BeTrue();

        var commercePlan = new ActionLocalMutationPlan();
        var commerceOverlay = new ActionLocalHolonOverlay(source.Object, commercePlan);
        (await commerceOverlay.GetByIdAsync(commerce.Id)).IsError.Should().BeTrue();
        commercePlan.IsWithinBounds().Should().BeFalse();
        commercePlan.Refusal.Should().Contain("Commerce holons");

        var newCommerceId = Guid.NewGuid();
        source.Setup(s => s.GetByIdAsync(newCommerceId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(AZOAResult<IHolon>.Failure("Holon not found."));

        var createCommercePlan = new ActionLocalMutationPlan();
        var createOverlay = new ActionLocalHolonOverlay(source.Object, createCommercePlan);
        var upsert = await createOverlay.UpsertAsync(new Holon { Id = newCommerceId, Name = "New", AssetType = CommerceHolonTypes.EscrowHold });
        upsert.IsError.Should().BeTrue();
        createCommercePlan.IsWithinBounds().Should().BeFalse();
    }

    // ── Ownership & webhook store recognition ───────────────────────────────

    [Fact]
    public async Task CommerceStripeObjectOwnership_recognizes_holds_and_subscriptions()
    {
        var executor = new Mock<ISurrealExecutor>();
        executor.Setup(e => e.QueryAsync<string>(
                It.Is<SurrealQuery>(q => q.Sql.Contains("commerce_hold")),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(["pi_hold_owned"]);
        executor.Setup(e => e.QueryAsync<string>(
                It.Is<SurrealQuery>(q => q.Sql.Contains("commerce_payment ") || q.Sql.Contains("commerce_payment_claim ")),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync([]);
        executor.Setup(e => e.QueryAsync<string>(
                It.Is<SurrealQuery>(q => q.Sql.Contains("commerce_subscription") && q.Sql.Contains("stripe_subscription_id")),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(["sub_owned"]);
        executor.Setup(e => e.QueryAsync<string>(
                It.Is<SurrealQuery>(q => q.Sql.Contains("commerce_subscription") && q.Sql.Contains("stripe_checkout_session_id")),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(["cs_sub_owned"]);

        var ownership = new CommerceStripeObjectOwnership(executor.Object);

        (await ownership.IsGoodsOwnedAsync("test", "acct_1", "pi_hold_owned")).Result.Should().BeTrue();
        (await ownership.IsSubscriptionOwnedAsync("test", "acct_1", "sub_owned")).Result.Should().BeTrue();
        (await ownership.IsSubscriptionSessionOwnedAsync("test", "acct_1", "cs_sub_owned")).Result.Should().BeTrue();
        (await ownership.IsSubscriptionOwnedAsync("test", "acct_1", null)).Result.Should().BeFalse();
    }

    [Fact]
    public async Task SurrealCommerceWebhookStore_recognizes_subscription_checkout_sessions_and_hold_intents()
    {
        var executor = new Mock<ISurrealExecutor>();
        executor.Setup(e => e.QueryAsync<string>(
                It.Is<SurrealQuery>(q => q.Sql.Contains("commerce_payment_claim")),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync([]);
        executor.Setup(e => e.QueryAsync<string>(
                It.Is<SurrealQuery>(q => q.Sql.Contains("commerce_payment ")),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync([]);
        executor.Setup(e => e.QueryAsync<string>(
                It.Is<SurrealQuery>(q => q.Sql.Contains("commerce_subscription")),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(["cs_sub_owned"]);
        executor.Setup(e => e.QueryAsync<string>(
                It.Is<SurrealQuery>(q => q.Sql.Contains("commerce_hold")),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(["pi_hold_owned"]);

        var store = new SurrealCommerceWebhookStore(executor.Object);

        (await store.OwnsCheckoutSessionAsync("test", "acct_1", "cs_sub_owned", null)).Result.Should().BeTrue();
        (await store.OwnsCheckoutSessionAsync("test", "acct_1", "", "pi_hold_owned")).Result.Should().BeTrue();
    }

    // ── Fakes ───────────────────────────────────────────────────────────────

    private sealed class FixedTimeProvider(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }

    private sealed class RecordingRelationWriter : ICommerceHolonRelationWriter
    {
        public HashSet<(Guid From, Guid To, string Kind)> Edges { get; } = [];

        public Task EnsureRelationAsync(Guid fromHolonId, Guid toHolonId, string kind, DateTimeOffset createdAt, CancellationToken ct = default)
        {
            Edges.Add((fromHolonId, toHolonId, kind));
            return Task.CompletedTask;
        }
    }

    private sealed class InMemoryHolonStore : IHolonStore
    {
        public Dictionary<Guid, Holon> Items { get; } = [];

        public Task<AZOAResult<IHolon>> GetByIdAsync(Guid id, CancellationToken ct = default)
            => Task.FromResult(Items.TryGetValue(id, out var found)
                ? AZOAResult<IHolon>.Success(Clone(found))
                : AZOAResult<IHolon>.Failure("Holon not found."));

        public Task<AZOAResult<IEnumerable<IHolon>>> QueryAsync(HolonQueryRequest? query = null, CancellationToken ct = default)
            => Task.FromResult(AZOAResult<IEnumerable<IHolon>>.Success(Items.Values.Select(Clone).Cast<IHolon>().ToList()));

        public Task<AZOAResult<IHolon>> UpsertAsync(IHolon holon, CancellationToken ct = default)
        {
            var id = holon.Id == Guid.Empty ? Guid.NewGuid() : holon.Id;
            holon.Id = id;
            Items[id] = Clone(holon);
            return Task.FromResult(AZOAResult<IHolon>.Success(Clone(Items[id])));
        }

        public Task<AZOAResult<bool>> DeleteAsync(Guid id, CancellationToken ct = default)
            => Task.FromResult(Items.Remove(id)
                ? AZOAResult<bool>.Success(true)
                : AZOAResult<bool>.Failure("Holon not found.", false));

        public Task<AZOAResult<bool>> TryReserveNftTransferAsync(Guid holonId, Guid sourceUserId, Guid targetUserId, string settlementKey, CancellationToken ct = default)
            => Task.FromResult(AZOAResult<bool>.Success(true));

        public Task<AZOAResult<bool>> FinalizeReservedNftTransferAsync(Guid holonId, Guid sourceUserId, Guid targetUserId, string settlementKey, CancellationToken ct = default)
            => Task.FromResult(AZOAResult<bool>.Success(true));

        public Task<AZOAResult<bool>> ReleaseNftTransferReservationAsync(Guid holonId, Guid sourceUserId, string settlementKey, CancellationToken ct = default)
            => Task.FromResult(AZOAResult<bool>.Success(true));

        private static Holon Clone(IHolon h) => new()
        {
            Id = h.Id,
            Name = h.Name,
            Description = h.Description,
            ParentHolonId = h.ParentHolonId,
            UserId = h.UserId,
            ProviderName = h.ProviderName,
            ChainId = h.ChainId,
            AssetType = h.AssetType,
            TokenId = h.TokenId,
            Metadata = new Dictionary<string, string>(h.Metadata, StringComparer.Ordinal),
            PeerHolonIds = new List<Guid>(h.PeerHolonIds),
            CreatedDate = h.CreatedDate,
            ModifiedDate = h.ModifiedDate,
            IsActive = h.IsActive,
            SourceHolonId = h.SourceHolonId,
            OriginUserId = h.OriginUserId,
            IsPublic = h.IsPublic,
        };
    }
}
