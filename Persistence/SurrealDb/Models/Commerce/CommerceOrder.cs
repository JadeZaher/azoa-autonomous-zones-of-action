// SPDX-License-Identifier: UNLICENSED
// Commerce persistence POCO; see Models/Commerce/AGENTS.md.

using SurrealForge.Client;
using SurrealForge.Client.Schema;

namespace AZOA.WebAPI.Persistence.SurrealDb.Models.Commerce;

[SurrealTable("commerce_order", Aggregate = "Order (spec 9)", Guardrail = "G6 SCHEMAFULL; additive, no unit-rail reference")]
[SurrealNote("request_key plus request_hash make order creation idempotent; policy_version is pinned at creation.")]
[Slice("commerce")]
[Index("commerce_order_request", Fields = new[] { "sub_product_id", "environment", "request_key" }, Unique = true)]
public sealed partial class CommerceOrder : ISurrealRecord
{
    public const string SchemaNameConst = "commerce_order";
    public string SchemaName => SchemaNameConst;
    [Id] public string Id { get; set; } = string.Empty;
    [Required(NotEmpty = true)] public string SubProductId { get; set; } = string.Empty;
    [Inside("test", "live")] public string Environment { get; set; } = string.Empty;
    [References(typeof(CommerceCredentialBinding), Optional = false)] public string BindingId { get; set; } = string.Empty;
    [Required(NotEmpty = true)] public string RequestKey { get; set; } = string.Empty;
    [Required(NotEmpty = true)] public string RequestHash { get; set; } = string.Empty;
    [Assert("$value >= 1")] public long PolicyVersion { get; set; }
    public string? BuyerUserId { get; set; }
    [Assert(CommerceAsserts.Money)] public long TotalMinor { get; set; }
    [Assert(CommerceAsserts.Usd)] [Default("\"USD\"")] public string Currency { get; set; } = "USD";
    [Inside("open", "paid", "delivered", "completed", "canceled", "refunded")] [Default("\"open\"")] public string Status { get; set; } = "open";
    [Default("0")] public long Version { get; set; } = 0;
    public DateTimeOffset CreatedAt { get; set; }
}
