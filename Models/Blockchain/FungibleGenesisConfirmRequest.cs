namespace AZOA.WebAPI.Models.Blockchain;

/// <summary>Operator's single irreversible genesis consent: the retyped total and network must equal the frozen definition.</summary>
public sealed record FungibleGenesisConfirmRequest(long Version, Guid RequestId, bool ConfirmIrreversible,
    string ExpectedTotalBaseUnits, string ExpectedNetwork);

/// <summary>Stable refusal codes of the single genesis confirm path; see Services/Fungible/AGENTS.md §genesis-single-confirm.</summary>
public static class GenesisConfirmCodes
{
    public const string InvalidRequest = "INVALID_REQUEST";
    public const string StaleOperatorSession = "STALE_OPERATOR_SESSION";
    public const string DefinitionMismatch = "GENESIS_DEFINITION_MISMATCH";
    public const string VersionChanged = "VERSION_CHANGED";
    public const string ReplayGuardMissing = "GENESIS_REPLAY_GUARD_MISSING";
    public const string LookupPending = "GENESIS_LOOKUP_PENDING";
    public const string LookupNeedsOperator = "GENESIS_LOOKUP_NEEDS_OPERATOR";
}
