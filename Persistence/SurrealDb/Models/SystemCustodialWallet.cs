// SPDX-License-Identifier: UNLICENSED
// Hand-authored SurrealDB POCO for the system_custodial_wallet table (custody-operators).

#nullable enable

using SurrealForge.Client;
using SurrealForge.Client.Schema;

namespace AZOA.WebAPI.Persistence.SurrealDb.Models;

[SurrealTable("system_custodial_wallet",
    Aggregate = "SystemCustodialWallet (Persistence/SurrealDb/Models/SystemCustodialWallet.cs)",
    Guardrail = "G6 SCHEMAFULL; platform-held wallet metadata, never key material")]
[SurrealNote("Metadata of a wallet the platform holds. The record id equals the wallet row id (N form); the encrypted key lives only on that wallet row so key rotation rewraps it. custodian_admin_id is the admin id (D form) or legacy-operator. See Services/Custody/AGENTS.md §system-wallets.")]
[Slice("wallet_nft")]
[Index("system_custodial_wallet_status", Fields = new[] { "status" })]
public partial class SystemCustodialWallet : ISurrealRecord
{
    public const string SchemaNameConst = "system_custodial_wallet";
    public string SchemaName => SchemaNameConst;

    public const string StatusActive = "active";
    public const string StatusArchived = "archived";

    [Id, Column(Order = 1)]
    [Required(NotEmpty = true)]
    public string Id { get; set; } = string.Empty;

    [Column(Order = 2)]
    [Required(NotEmpty = true)]
    public string Chain { get; set; } = string.Empty;

    [Column(Order = 3)]
    [Required(NotEmpty = true)]
    public string Address { get; set; } = string.Empty;

    [Column(Order = 4)]
    [Required(NotEmpty = true)]
    public string Label { get; set; } = string.Empty;

    [Column(Order = 5)]
    public string? Purpose { get; set; }

    [Column(Order = 6)]
    [Inside("active", "archived")]
    public string Status { get; set; } = StatusActive;

    [Column(Order = 7)]
    [Required(NotEmpty = true)]
    public string CustodianAdminId { get; set; } = string.Empty;

    [Column(Order = 8)]
    [Default("1")]
    public long Revision { get; set; } = 1;

    [Column(Order = 9)]
    public DateTimeOffset CreatedAt { get; set; }

    [Column(Order = 10)]
    public DateTimeOffset UpdatedAt { get; set; }
}
