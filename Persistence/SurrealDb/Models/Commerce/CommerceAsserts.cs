// SPDX-License-Identifier: UNLICENSED
// Shared SurrealQL assertions for commerce money columns; see Models/Commerce/AGENTS.md.

namespace AZOA.WebAPI.Persistence.SurrealDb.Models.Commerce;

internal static class CommerceAsserts
{
    /// <summary>Non-negative minor units with an upper bound.</summary>
    public const string Money = "$value >= 0 AND $value <= 100000000000";

    /// <summary>Signed minor units (ledger and funds events) with the same bound.</summary>
    public const string SignedMoney = "$value >= -100000000000 AND $value <= 100000000000";

    /// <summary>Only USD is supported in the first phases.</summary>
    public const string Usd = "$value = \"USD\"";
}
