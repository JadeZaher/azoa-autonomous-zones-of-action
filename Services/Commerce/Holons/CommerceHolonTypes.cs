// SPDX-License-Identifier: UNLICENSED

namespace AZOA.WebAPI.Services.Commerce.Holons;

/// <summary>Canonical asset types, entity kinds, and relation kinds for commerce holon projections (spec §7.1).</summary>
public static class CommerceHolonTypes
{
    public const string Prefix = "Commerce";
    public const string ProviderName = "azoa-commerce";

    public const string Broker = "CommerceBroker";
    public const string SubProduct = "CommerceSubProduct";
    public const string Payee = "CommercePayee";
    public const string EscrowHold = "CommerceEscrowHold";
    public const string Subscription = "CommerceSubscription";

    public static readonly IReadOnlySet<string> All = new HashSet<string>(StringComparer.Ordinal)
    {
        Broker,
        SubProduct,
        Payee,
        EscrowHold,
        Subscription,
    };

    /// <summary>Prefix-based guard check (never depends on holon_type_registry, which an operator can deactivate).</summary>
    public static bool IsCommerceHolonType(string? assetType)
        => !string.IsNullOrWhiteSpace(assetType)
           && assetType.Trim().StartsWith(Prefix, StringComparison.OrdinalIgnoreCase);

    public static class EntityKinds
    {
        public const string Broker = "broker";
        public const string SubProduct = "sub_product";
        public const string Payee = "payee";
        public const string Hold = "hold";
        public const string Subscription = "subscription";
    }

    public static class RelationKinds
    {
        public const string ParentOf = "parent_of";
        public const string PeerOf = "peer_of";
        public const string HoldForPayee = "hold_for_payee";
        public const string SubscriptionForPayee = "subscription_for_payee";
    }
}
