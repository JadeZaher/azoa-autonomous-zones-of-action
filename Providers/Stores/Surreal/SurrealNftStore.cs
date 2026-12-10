using System.Text.Json;
using System.Text.Json.Serialization;
using SurrealForge.Client;
using SurrealForge.Client.Json;
using SurrealForge.Client.Query;
using AZOA.WebAPI.Interfaces;
using AZOA.WebAPI.Interfaces.Managers;
using AZOA.WebAPI.Interfaces.Stores;
using AZOA.WebAPI.Models;
using AZOA.WebAPI.Models.Responses;
using GeneratedNft = AZOA.WebAPI.Persistence.SurrealDb.Models.NftOwnership;
using AZOA.WebAPI.Core.Surreal;

namespace AZOA.WebAPI.Providers.Stores.Surreal;

/// <summary>
/// SurrealDB-backed <see cref="INftStore"/>. Maps between legacy domain
/// models (<see cref="UserNFT"/>, <see cref="HolonNFTBinding"/>,
/// <see cref="WalletNFTBinding"/>) and SurrealDB tables:
/// <list type="bullet">
///   <item><c>nft_ownership</c> — generated POCO (<see cref="GeneratedNft"/>)</item>
///   <item><c>holon_nft_binding</c> — no generated POCO; uses inline record type</item>
///   <item><c>wallet_nft_binding</c> — no generated POCO; uses inline record type</item>
/// </list>
///
/// UserNFT composite lookup: (ChainType, ContractAddress, TokenId) with
/// <c>is_current = true</c> to select live ownership rows only.
/// </summary>
public sealed class SurrealNftStore : INftStore, ICredentialIssuerStore
{
    private const string HolonBindingTable  = "holon_nft_binding";
    private const string WalletBindingTable = "wallet_nft_binding";

    private static readonly JsonSerializerOptions BindingJsonOpts = SurrealJsonOptions.Default;

    private readonly ISurrealExecutor _executor;

    public SurrealNftStore(ISurrealExecutor executor)
    {
        _executor = executor;
    }

    // ── UserNFT ─────────────────────────────────────────────────────────────

    public async Task<AZOAResult<IUserNFT>> UpsertUserNFTAsync(
        IUserNFT userNFT, CancellationToken ct = default)
    {
        try
        {
            if (userNFT.Id == Guid.Empty)
                userNFT.Id = Guid.NewGuid();

            // D41: a soulbound row whose issuer IS its holder is the vacuous credential the whole
            // rail failed on -- "only the issuer may revoke" would then authorize the holder to take
            // their own credential back. Refused BEFORE the row is written, so no such row can enter
            // the database at all, whichever seam calls in.
            if (userNFT.IsSoulbound && userNFT.IssuerUserId != Guid.Empty
                && userNFT.IssuerUserId == userNFT.UserId)
                return new AZOAResult<IUserNFT>
                {
                    IsError = true,
                    Message =
                        $"Credential {userNFT.Id} names the same party as issuer and holder. A "
                      + "self-issued credential makes the D19 revocation check decide nothing; "
                      + "refusing to write one."
                };

            var poco   = ToNftPoco(userNFT);
            var id     = SurrealId.ToSurrealId(userNFT.Id);

            // Enforce (chain_type, contract_address, token_id, is_current = true) singleton AND
            // write-once issuer_user_id inside one BEGIN..COMMIT transaction.
            var statements = new List<SurrealQuery> { SurrealQuery.Of("BEGIN") };
            if (!string.IsNullOrWhiteSpace(poco.TokenId))
            {
                statements.Add(SurrealQuery.Of("""
                    UPDATE type::table($_t) SET is_current = false
                    WHERE id != type::record($_t, $_id)
                      AND chain_type = $_chain
                      AND contract_address = $_contract
                      AND token_id = $_token
                      AND is_current = true
                    RETURN NONE
                    """)
                    .WithParam("_t", GeneratedNft.SchemaNameConst)
                    .WithParam("_id", id)
                    .WithParam("_chain", poco.ChainType)
                    .WithParam("_contract", poco.ContractAddress)
                    .WithParam("_token", poco.TokenId));
            }
            statements.Add(SurrealGeneratedStatementScope.Apply(SurrealWriter.Upsert(poco), "upsert"));
            if (userNFT.IsSoulbound && userNFT.IssuerUserId != Guid.Empty)
            {
                statements.Add(SetIssuerUserIdInBatchQuery(userNFT.Id, userNFT.IssuerUserId));
                statements.Add(SurrealQuery.Of("IF $_stamped = NONE { THROW 'CREDENTIAL_ISSUER_CONFLICT' }"));
            }
            statements.Add(SurrealQuery.Of("COMMIT"));

            var resp = await _executor.ExecuteAsync(SurrealQuery.Combine(statements.ToArray()), ct);
            resp.EnsureAllOk();

            var saved  = await _executor.QuerySingleAsync<GeneratedNft>(SurrealQuery.SelectById(GeneratedNft.SchemaNameConst, id), ct);
            var result = saved is not null ? FromPoco(saved) : userNFT;

            return new AZOAResult<IUserNFT> { Result = result, Message = "Saved." };
        }
        catch (SurrealStatementException ex) when (ex.Message.Contains("CREDENTIAL_ISSUER_CONFLICT", StringComparison.Ordinal))
        {
            return new AZOAResult<IUserNFT>
            {
                IsError = true,
                Message = $"Credential {userNFT.Id} already records a different issuer; refusing to re-point revocation authority."
            };
        }
        catch (Exception ex)
        {
            return new AZOAResult<IUserNFT>().CaptureException(ex, "SurrealNftStore.UpsertUserNFTAsync failed.");
        }
    }

    public async Task<AZOAResult<IUserNFT>> GetUserNFTByIdAsync(
        Guid id, CancellationToken ct = default)
    {
        try
        {
            var q = SurrealQuery.SelectById(GeneratedNft.SchemaNameConst, SurrealId.ToSurrealId(id));
            var row = await _executor.QuerySingleAsync<GeneratedNft>(q, ct);
            return new AZOAResult<IUserNFT>
            {
                IsError = row == null,
                Message = row == null ? "NFT not found." : "Success",
                Result  = row == null ? null : FromPoco(row)
            };
        }
        catch (Exception ex)
        {
            return new AZOAResult<IUserNFT>().CaptureException(ex, "SurrealNftStore.GetUserNFTByIdAsync failed.");
        }
    }

    public async Task<AZOAResult<IUserNFT>> GetUserNFTByTokenIdAsync(
        string chainType, string nftContractAddress, string tokenId, CancellationToken ct = default)
    {
        try
        {
            // Composite lookup: (chain_type, contract_address, token_id) with is_current = true
            var q = SurrealQuery<GeneratedNft>.From()
                .Where(n => n.ChainType       == chainType)
                .Where(n => n.ContractAddress == nftContractAddress)
                .Where(n => n.TokenId         == tokenId)
                .Where(n => n.IsCurrent       == true)
                .Limit(1);

            var rows = await _executor.QueryAsync<GeneratedNft>(q, ct);
            var row  = rows.Count > 0 ? rows[0] : null;

            return new AZOAResult<IUserNFT>
            {
                IsError = row == null,
                Message = row == null ? "NFT not found." : "Success",
                Result  = row == null ? null : FromPoco(row)
            };
        }
        catch (Exception ex)
        {
            return new AZOAResult<IUserNFT>().CaptureException(ex, "SurrealNftStore.GetUserNFTByTokenIdAsync failed.");
        }
    }

    public async Task<AZOAResult<IEnumerable<IUserNFT>>> GetUserNFTsByUserAsync(
        Guid userId, CancellationToken ct = default)
    {
        try
        {
            var userLink = SurrealLink.ToLink("user", SurrealId.ToSurrealId(userId));
            var q = SurrealQuery<GeneratedNft>.From()
                .Where(n => n.UserId == userLink);

            var rows = await _executor.QueryAsync<GeneratedNft>(q, ct);
            return new AZOAResult<IEnumerable<IUserNFT>>
            {
                Result  = rows.Select(FromPoco).ToList(),
                Message = "Success"
            };
        }
        catch (Exception ex)
        {
            return new AZOAResult<IEnumerable<IUserNFT>>().CaptureException(ex,
                $"SurrealNftStore.GetUserNFTsByUserAsync failed: {ex.Message}");
        }
    }

    public async Task<AZOAResult<bool>> DeleteUserNFTAsync(
        Guid id, CancellationToken ct = default)
    {
        try
        {
            var checkQ   = SurrealQuery.SelectById(GeneratedNft.SchemaNameConst, SurrealId.ToSurrealId(id));
            var existing = await _executor.QuerySingleAsync<GeneratedNft>(checkQ, ct);
            if (existing == null)
                return new AZOAResult<bool> { IsError = true, Message = "NFT not found.", Result = false };

            var q = SurrealQuery.DeleteById(GeneratedNft.SchemaNameConst, SurrealId.ToSurrealId(id));
            await _executor.ExecuteAsync(q, ct);

            return new AZOAResult<bool> { Result = true, Message = "Deleted." };
        }
        catch (Exception ex)
        {
            return new AZOAResult<bool>().CaptureException(ex,
                $"SurrealNftStore.DeleteUserNFTAsync failed: {ex.Message}");
        }
    }

    // ── HolonNFTBinding ───────────────────────────────────────────────────────

    public async Task<AZOAResult<IHolonNFTBinding>> UpsertHolonNFTBindingAsync(
        IHolonNFTBinding binding, CancellationToken ct = default)
    {
        try
        {
            if (binding.Id == Guid.Empty)
                binding.Id = Guid.NewGuid();

            var poco   = ToHolonBindingPoco(binding);
            var surrId = poco.Id;

            var q = SurrealQuery
                .Of("UPSERT type::record($_t, $_id) CONTENT $_body RETURN AFTER")
                .WithParam("_t",    HolonBindingTable)
                .WithParam("_id",   surrId)
                .WithParam("_body", poco);

            var resp = await _executor.ExecuteAsync(q, ct);
            resp.EnsureAllOk();

            var saved  = resp.GetValues<SurrealHolonBinding>(0, BindingJsonOpts);
            var result = saved.Count > 0 ? FromSurrealHolonBinding(saved[0]) : binding;

            return new AZOAResult<IHolonNFTBinding> { Result = result, Message = "Saved." };
        }
        catch (Exception ex)
        {
            return new AZOAResult<IHolonNFTBinding>().CaptureException(ex,
                $"SurrealNftStore.UpsertHolonNFTBindingAsync failed: {ex.Message}");
        }
    }

    public async Task<AZOAResult<IHolonNFTBinding>> GetHolonNFTBindingByIdAsync(
        Guid id, CancellationToken ct = default)
    {
        try
        {
            var q   = SurrealQuery.SelectById(HolonBindingTable, SurrealId.ToSurrealId(id));
            var row = await _executor.QuerySingleAsync<SurrealHolonBinding>(q, ct);
            return new AZOAResult<IHolonNFTBinding>
            {
                IsError = row == null,
                Message = row == null ? "Binding not found." : "Success",
                Result  = row == null ? null : FromSurrealHolonBinding(row)
            };
        }
        catch (Exception ex)
        {
            return new AZOAResult<IHolonNFTBinding>().CaptureException(ex,
                $"SurrealNftStore.GetHolonNFTBindingByIdAsync failed: {ex.Message}");
        }
    }

    public async Task<AZOAResult<IEnumerable<IHolonNFTBinding>>> GetHolonNFTBindingsByUserNFTAsync(
        Guid userNFTId, CancellationToken ct = default)
    {
        try
        {
            var userNftId = SurrealId.ToSurrealId(userNFTId);
            var q = SurrealQuery<SurrealHolonBinding>.From()
                .Where(b => b.UserNftId == userNftId);

            var rows = await _executor.QueryAsync<SurrealHolonBinding>(q, ct);
            return new AZOAResult<IEnumerable<IHolonNFTBinding>>
            {
                Result  = rows.Select(FromSurrealHolonBinding).ToList(),
                Message = "Success"
            };
        }
        catch (Exception ex)
        {
            return new AZOAResult<IEnumerable<IHolonNFTBinding>>().CaptureException(ex,
                $"SurrealNftStore.GetHolonNFTBindingsByUserNFTAsync failed: {ex.Message}");
        }
    }

    public async Task<AZOAResult<bool>> DeleteHolonNFTBindingAsync(
        Guid id, CancellationToken ct = default)
    {
        try
        {
            var checkQ   = SurrealQuery.SelectById(HolonBindingTable, SurrealId.ToSurrealId(id));
            var existing = await _executor.QuerySingleAsync<SurrealHolonBinding>(checkQ, ct);
            if (existing == null)
                return new AZOAResult<bool> { IsError = true, Message = "Binding not found.", Result = false };

            var q = SurrealQuery.DeleteById(HolonBindingTable, SurrealId.ToSurrealId(id));
            await _executor.ExecuteAsync(q, ct);

            return new AZOAResult<bool> { Result = true, Message = "Deleted." };
        }
        catch (Exception ex)
        {
            return new AZOAResult<bool>().CaptureException(ex,
                $"SurrealNftStore.DeleteHolonNFTBindingAsync failed: {ex.Message}");
        }
    }

    // ── WalletNFTBinding ──────────────────────────────────────────────────────

    public async Task<AZOAResult<IWalletNFTBinding>> UpsertWalletNFTBindingAsync(
        IWalletNFTBinding binding, CancellationToken ct = default)
    {
        try
        {
            if (binding.Id == Guid.Empty)
                binding.Id = Guid.NewGuid();

            var poco   = ToWalletBindingPoco(binding);
            var surrId = poco.Id;

            var q = SurrealQuery
                .Of("UPSERT type::record($_t, $_id) CONTENT $_body RETURN AFTER")
                .WithParam("_t",    WalletBindingTable)
                .WithParam("_id",   surrId)
                .WithParam("_body", poco);

            var resp = await _executor.ExecuteAsync(q, ct);
            resp.EnsureAllOk();

            var saved  = resp.GetValues<SurrealWalletBinding>(0, BindingJsonOpts);
            var result = saved.Count > 0 ? FromSurrealWalletBinding(saved[0]) : binding;

            return new AZOAResult<IWalletNFTBinding> { Result = result, Message = "Saved." };
        }
        catch (Exception ex)
        {
            return new AZOAResult<IWalletNFTBinding>().CaptureException(ex,
                $"SurrealNftStore.UpsertWalletNFTBindingAsync failed: {ex.Message}");
        }
    }

    public async Task<AZOAResult<IWalletNFTBinding>> GetWalletNFTBindingByIdAsync(
        Guid id, CancellationToken ct = default)
    {
        try
        {
            var q   = SurrealQuery.SelectById(WalletBindingTable, SurrealId.ToSurrealId(id));
            var row = await _executor.QuerySingleAsync<SurrealWalletBinding>(q, ct);
            return new AZOAResult<IWalletNFTBinding>
            {
                IsError = row == null,
                Message = row == null ? "Binding not found." : "Success",
                Result  = row == null ? null : FromSurrealWalletBinding(row)
            };
        }
        catch (Exception ex)
        {
            return new AZOAResult<IWalletNFTBinding>().CaptureException(ex,
                $"SurrealNftStore.GetWalletNFTBindingByIdAsync failed: {ex.Message}");
        }
    }

    public async Task<AZOAResult<IEnumerable<IWalletNFTBinding>>> GetWalletNFTBindingsByUserNFTAsync(
        Guid userNFTId, CancellationToken ct = default)
    {
        try
        {
            var userNftId = SurrealId.ToSurrealId(userNFTId);
            var q = SurrealQuery<SurrealWalletBinding>.From()
                .Where(b => b.UserNftId == userNftId);

            var rows = await _executor.QueryAsync<SurrealWalletBinding>(q, ct);
            return new AZOAResult<IEnumerable<IWalletNFTBinding>>
            {
                Result  = rows.Select(FromSurrealWalletBinding).ToList(),
                Message = "Success"
            };
        }
        catch (Exception ex)
        {
            return new AZOAResult<IEnumerable<IWalletNFTBinding>>().CaptureException(ex,
                $"SurrealNftStore.GetWalletNFTBindingsByUserNFTAsync failed: {ex.Message}");
        }
    }

    public async Task<AZOAResult<bool>> DeleteWalletNFTBindingAsync(
        Guid id, CancellationToken ct = default)
    {
        try
        {
            var checkQ   = SurrealQuery.SelectById(WalletBindingTable, SurrealId.ToSurrealId(id));
            var existing = await _executor.QuerySingleAsync<SurrealWalletBinding>(checkQ, ct);
            if (existing == null)
                return new AZOAResult<bool> { IsError = true, Message = "Binding not found.", Result = false };

            var q = SurrealQuery.DeleteById(WalletBindingTable, SurrealId.ToSurrealId(id));
            await _executor.ExecuteAsync(q, ct);

            return new AZOAResult<bool> { Result = true, Message = "Deleted." };
        }
        catch (Exception ex)
        {
            return new AZOAResult<bool>().CaptureException(ex,
                $"SurrealNftStore.DeleteWalletNFTBindingAsync failed: {ex.Message}");
        }
    }

    // ── Helpers — Id encoding ─────────────────────────────────────────────────



    // ── ICredentialIssuerStore — the D19 issuer column ────────────────────────
    // The issuer is read and written HERE rather than through the IUserNFT mapping
    // below because IUserNFT carries no issuer property, and the only alternative
    // carrier on that model — the caller-writable Attributes bag — would let a
    // holder name themselves issuer and revoke their own credential. The column is
    // the durable home; these two methods are its whole surface.

    /// <inheritdoc />
    public async Task<AZOAResult<CredentialOwnershipRecord?>> FindCurrentByAssetIdAsync(
        string chainType, string assetId, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(chainType) || string.IsNullOrWhiteSpace(assetId))
            return new AZOAResult<CredentialOwnershipRecord?>
            {
                IsError = true,
                Message = "A chain type and asset id are required to look up a credential."
            };

        try
        {
            // Live ownership only: is_current = false rows are transfer history and
            // must never authorize a revocation of the asset's present holder.
            var q = SurrealQuery<GeneratedNft>.From()
                .Where(n => n.ChainType == chainType)
                .Where(n => n.TokenId   == assetId)
                .Where(n => n.IsCurrent == true)
                .Limit(1);

            var rows = await _executor.QueryAsync<GeneratedNft>(q, ct);
            var row  = rows.Count > 0 ? rows[0] : null;

            return new AZOAResult<CredentialOwnershipRecord?>
            {
                Message = row is null ? "Credential not found." : "Success",
                Result  = row is null ? null : ToCredentialRecord(row)
            };
        }
        catch (Exception ex)
        {
            return new AZOAResult<CredentialOwnershipRecord?>().CaptureException(ex, "SurrealNftStore.FindCurrentByAssetIdAsync failed.");
        }
    }

    private static SurrealQuery SetIssuerUserIdInBatchQuery(Guid credentialId, Guid issuerUserId)
        => SurrealQuery.Of("LET $_stamped = (UPDATE ONLY type::record($_t, $_id) SET issuer_user_id = $_issuer WHERE issuer_user_id IS NONE OR issuer_user_id = $_issuer RETURN AFTER)")
            .WithParam("_t", GeneratedNft.SchemaNameConst)
            .WithParam("_id", SurrealId.ToSurrealId(credentialId))
            .WithParam("_issuer", SurrealRecordParam.Of("user", SurrealId.ToSurrealId(issuerUserId)));

    /// <inheritdoc />
    public async Task<AZOAResult<bool>> SetIssuerUserIdAsync(
        Guid credentialId, Guid issuerUserId, CancellationToken ct = default)
    {
        if (credentialId == Guid.Empty || issuerUserId == Guid.Empty)
            return new AZOAResult<bool>
            {
                IsError = true,
                Result = false,
                Message = "A credential id and a non-empty issuer id are required."
            };

        try
        {
            // Targeted single-column UPDATE rather than a full-row upsert: the mint
            // path stamps the issuer without having to round-trip (and therefore
            // risk rewriting) every other column on the row.
            //
            // WHERE issuer_user_id IS NONE makes the column write-ONCE in the database
            // itself, not merely by convention in the caller. The issuer decides who may
            // claw a credential back, so a later write that re-pointed it -- from an
            // ownership change, a metadata edit, or a racing request -- would hand the
            // revocation authority to a different party.
            var query = SurrealQuery
                .Of("UPDATE type::record($_t, $_id) SET issuer_user_id = $_issuer WHERE issuer_user_id IS NONE RETURN AFTER")
                .WithParam("_t", GeneratedNft.SchemaNameConst)
                .WithParam("_id", SurrealId.ToSurrealId(credentialId))
                .WithParam("_issuer", SurrealRecordParam.Of("user", SurrealId.ToSurrealId(issuerUserId)));

            var resp = await _executor.ExecuteAsync(query, ct);
            resp.EnsureAllOk();

            if (resp.GetValues<GeneratedNft>(0).FirstOrDefault() is not null)
                return new AZOAResult<bool> { Result = true, Message = "Issuer recorded." };

            // Zero rows matched: either the row does not exist, or it already carries an
            // issuer. Read it to say WHICH -- re-stamping a DIFFERENT issuer is refused,
            // but re-stamping the same one is the idempotent retry of a mint and must
            // not fail it.
            var existing = await _executor.QuerySingleAsync<GeneratedNft>(
                SurrealQuery.SelectById(GeneratedNft.SchemaNameConst, SurrealId.ToSurrealId(credentialId)), ct);
            if (existing is null)
                return new AZOAResult<bool> { IsError = true, Result = false, Message = "Credential not found." };

            return ParseUserLink(existing.IssuerUserId) == issuerUserId
                ? new AZOAResult<bool> { Result = true, Message = "Issuer already recorded." }
                : new AZOAResult<bool>
                  {
                      IsError = true,
                      Result  = false,
                      Message =
                          $"Credential {credentialId} already records a different issuer. Refusing to "
                        + "re-point the anchor that decides who may revoke it."
                  };
        }
        catch (Exception ex)
        {
            return new AZOAResult<bool>().CaptureException(ex, "SurrealNftStore.SetIssuerUserIdAsync failed.");
        }
    }

    /// <inheritdoc />
    public async Task<AZOAResult<bool>> RecordCredentialRevokedAsync(
        Guid credentialId, Guid issuerUserId, string issuerAddress, CancellationToken ct = default)
    {
        if (credentialId == Guid.Empty || issuerUserId == Guid.Empty || string.IsNullOrWhiteSpace(issuerAddress))
            return new AZOAResult<bool>
            {
                IsError = true,
                Result  = false,
                Message = "A credential id, an issuer, and the issuer's address are required to record a revocation."
            };

        try
        {
            var id = SurrealId.ToSurrealId(credentialId);
            var issuerId = SurrealId.ToSurrealId(issuerUserId);
            // Atomic BEGIN..COMMIT: re-point the live ownership row to the issuer, mark it inactive,
            // and mirror revocation onto nft_asset_authority so ownership and authority never diverge.
            var query = SurrealQuery.Combine(
                SurrealQuery.Of("BEGIN"),
                SurrealQuery.Of("""
                    LET $_revoked = (UPDATE ONLY type::record($_t, $_id)
                        SET user_id = $_issuer, current_owner = type::string($_owner), is_active = false, last_transfer_date = time::now()
                        WHERE is_current = true AND is_soulbound = true AND is_active = true AND issuer_user_id = $_issuer
                        RETURN AFTER)
                    """)
                    .WithParam("_t", GeneratedNft.SchemaNameConst)
                    .WithParam("_id", id)
                    .WithParam("_issuer", SurrealRecordParam.Of("user", issuerId))
                    .WithParam("_owner", issuerAddress.Trim()),
                SurrealQuery.Of("IF $_revoked = NONE { THROW 'CREDENTIAL_REVOKE_GUARD_FAILED' }"),
                SurrealQuery.Of("""
                    UPDATE nft_asset_authority
                        SET holder_user_id = $_issuer_id, owner_address = type::string($_owner), revoked = true, version += 1, updated_at = time::now()
                        WHERE nft_id = $_id AND burned = false AND revoked = false
                        RETURN NONE
                    """)
                    .WithParam("_issuer_id", issuerId),
                SurrealQuery.Of("COMMIT"));

            var resp = await _executor.ExecuteAsync(query, ct);
            resp.EnsureAllOk();

            return new AZOAResult<bool> { Result = true, Message = "Ownership returned to the issuer." };
        }
        catch (SurrealStatementException ex) when (ex.Message.Contains("CREDENTIAL_REVOKE_GUARD_FAILED", StringComparison.Ordinal))
        {
            return new AZOAResult<bool>
            {
                IsError = true,
                Result  = false,
                Message = "Credential is not an active revocable holding for this issuer."
            };
        }
        catch (Exception ex)
        {
            return new AZOAResult<bool>().CaptureException(ex, "SurrealNftStore.RecordCredentialRevokedAsync failed.");
        }
    }

    /// <summary>Projects the ownership POCO onto the credential view, issuer included.</summary>
    private static CredentialOwnershipRecord ToCredentialRecord(GeneratedNft p) => new()
    {
        Id            = SurrealId.FromSurrealId(p.Id),
        HolderUserId  = SurrealId.FromSurrealId(SurrealLink.FromLink(p.UserId)!),
        HolderAddress = p.CurrentOwner,
        IssuerUserId  = ParseUserLink(p.IssuerUserId),
        IsSoulbound   = p.IsSoulbound,
        ChainType     = p.ChainType,
        TokenId       = p.TokenId,
    };

    /// <summary>
    /// Reads an optional <c>user</c> record link as a Guid. Anything unreadable comes
    /// back null so the caller fails closed rather than authorizing on a guess.
    /// </summary>
    private static Guid? ParseUserLink(string? link)
    {
        if (string.IsNullOrWhiteSpace(link)) return null;
        var bare = SurrealLink.FromLink(link);
        if (string.IsNullOrWhiteSpace(bare)) return null;
        try
        {
            var id = SurrealId.FromSurrealId(bare);
            return id == Guid.Empty ? null : id;
        }
        catch
        {
            return null;
        }
    }

    // ── UserNFT mapping ─────────────────────────────────────────────────────

    private static GeneratedNft ToNftPoco(IUserNFT n)
    {
        // ALWAYS serialize (empty → `{}`) so the SET-based upsert REPLACES the
        // column; see Providers/Stores/Surreal/AGENTS.md §set-omits-null.
        JsonElement? attributesJson = JsonSerializer.SerializeToElement(n.Attributes, SurrealJsonOptions.Default);

        return new GeneratedNft
        {
            Id                = SurrealId.ToSurrealId(n.Id),
            UserId          = SurrealLink.ToLink("user", SurrealId.ToSurrealId(n.UserId))!,
            ChainType         = n.ChainType,
            ContractAddress   = n.NFTContractAddress,
            TokenId           = n.TokenId,
            TokenStandard     = n.TokenStandard,
            MetadataUri       = n.MetadataURI,
            ImageUri          = n.ImageURI,
            Name              = n.Name,
            Description       = n.Description,
            Attributes        = attributesJson,
            RoyaltyPercentage = n.RoyaltyPercentage,
            RoyaltyRecipient  = n.RoyaltyRecipient,
            IsSoulbound       = n.IsSoulbound,
            IsTransferable    = n.IsTransferable,
            IsCurrent         = true,
            CurrentOwner      = n.CurrentOwner,
            // IssuerUserId (D19/D41) is deliberately LEFT NULL here and is NOT the
            // §set-omits-null case above: SurrealWriter omits null option<> fields
            // from the SET, so an ordinary UserNFT upsert (a transfer, a metadata
            // edit) preserves whatever issuer the row already carries instead of
            // wiping the authorization anchor. It is written only through
            // ICredentialIssuerStore.SetIssuerUserIdAsync, whose SQL guard makes the
            // column write-once in the database rather than by caller convention.
            IsActive          = n.IsActive,
            MintedDate        = new DateTimeOffset(
                                    DateTime.SpecifyKind(n.MintedDate, DateTimeKind.Utc)),
            LastTransferDate  = n.LastTransferDate.HasValue
                                ? new DateTimeOffset(
                                      DateTime.SpecifyKind(n.LastTransferDate.Value, DateTimeKind.Utc))
                                : null
        };
    }

    private static UserNFT FromPoco(GeneratedNft p)
    {
        Dictionary<string, string> attributes = new();
        if (p.Attributes.HasValue)
        {
            try
            {
                var deserialized = JsonSerializer.Deserialize<Dictionary<string, string>>(
                    p.Attributes.Value.GetRawText(), SurrealJsonOptions.Default);
                if (deserialized != null)
                    attributes = deserialized;
            }
            catch { /* best-effort */ }
        }

        return new UserNFT
        {
            Id                  = SurrealId.FromSurrealId(p.Id),
            UserId            = SurrealId.FromSurrealId(SurrealLink.FromLink(p.UserId)!),
            ChainType           = p.ChainType,
            NFTContractAddress  = p.ContractAddress,
            TokenId             = p.TokenId,
            TokenStandard       = p.TokenStandard,
            MetadataURI         = p.MetadataUri,
            ImageURI            = p.ImageUri,
            Name                = p.Name,
            Description         = p.Description,
            Attributes          = attributes,
            RoyaltyPercentage   = p.RoyaltyPercentage,
            RoyaltyRecipient    = p.RoyaltyRecipient,
            IsSoulbound         = p.IsSoulbound,
            IsTransferable      = p.IsTransferable,
            // D41: the issuer IS projected now, so a round-tripped soulbound row re-stamps the
            // SAME issuer (idempotent under the WHERE issuer_user_id IS NONE write-once guard)
            // instead of arriving issuerless and looking like a self-minted badge. It is NOT an
            // authorization input: the revoke decision reads the column through
            // ICredentialIssuerStore.FindCurrentByAssetIdAsync, never this in-memory copy, and the
            // database guard means a forged value on an inbound row can never re-point an issuer
            // that is already recorded.
            IssuerUserId        = ParseUserLink(p.IssuerUserId) ?? Guid.Empty,
            CurrentOwner        = p.CurrentOwner,
            IsActive            = p.IsActive,
            MintedDate          = p.MintedDate.UtcDateTime,
            LastTransferDate    = p.LastTransferDate?.UtcDateTime
        };
    }

    // ── HolonNFTBinding mapping ───────────────────────────────────────────────

    private static SurrealHolonBinding ToHolonBindingPoco(IHolonNFTBinding b)
    {
        JsonElement? permissionsJson = null;
        if (b.Permissions.Count > 0)
        {
            var raw = JsonSerializer.Serialize(b.Permissions, SurrealJsonOptions.Default);
            using var doc = JsonDocument.Parse(raw);
            permissionsJson = doc.RootElement.Clone();
        }

        return new SurrealHolonBinding
        {
            Id              = SurrealId.ToSurrealId(b.Id),
            HolonId         = SurrealId.ToSurrealId(b.HolonId),
            UserNftId     = SurrealId.ToSurrealId(b.UserNFTId),
            Role            = b.Role,
            PermissionLevel = b.PermissionLevel,
            Permissions     = permissionsJson,
            CreatedDate     = new DateTimeOffset(
                                  DateTime.SpecifyKind(b.CreatedDate, DateTimeKind.Utc)),
            LastUpdatedDate = b.LastUpdatedDate.HasValue
                              ? new DateTimeOffset(
                                    DateTime.SpecifyKind(b.LastUpdatedDate.Value, DateTimeKind.Utc))
                              : null,
            IsActive        = b.IsActive
        };
    }

    private static HolonNFTBinding FromSurrealHolonBinding(SurrealHolonBinding s)
    {
        Dictionary<string, string> perms = new();
        if (s.Permissions.HasValue)
        {
            try
            {
                var d = JsonSerializer.Deserialize<Dictionary<string, string>>(
                    s.Permissions.Value.GetRawText(), SurrealJsonOptions.Default);
                if (d != null) perms = d;
            }
            catch { /* best-effort */ }
        }

        return new HolonNFTBinding
        {
            Id              = SurrealId.FromSurrealId(s.Id),
            HolonId         = SurrealId.FromSurrealId(s.HolonId),
            UserNFTId     = SurrealId.FromSurrealId(s.UserNftId),
            Role            = s.Role,
            PermissionLevel = s.PermissionLevel,
            Permissions     = perms,
            CreatedDate     = s.CreatedDate.UtcDateTime,
            LastUpdatedDate = s.LastUpdatedDate?.UtcDateTime,
            IsActive        = s.IsActive
        };
    }

    // ── WalletNFTBinding mapping ──────────────────────────────────────────────

    private static SurrealWalletBinding ToWalletBindingPoco(IWalletNFTBinding b)
    {
        JsonElement? permissionsJson = null;
        if (b.AccessPermissions.Count > 0)
        {
            var raw = JsonSerializer.Serialize(b.AccessPermissions, SurrealJsonOptions.Default);
            using var doc = JsonDocument.Parse(raw);
            permissionsJson = doc.RootElement.Clone();
        }

        return new SurrealWalletBinding
        {
            Id                = SurrealId.ToSurrealId(b.Id),
            WalletId          = SurrealId.ToSurrealId(b.WalletId),
            UserNftId       = SurrealId.ToSurrealId(b.UserNFTId),
            BindingType       = b.BindingType,
            AccessLevel       = b.AccessLevel,
            AccessPermissions = permissionsJson,
            CreatedDate       = new DateTimeOffset(
                                    DateTime.SpecifyKind(b.CreatedDate, DateTimeKind.Utc)),
            LastUpdatedDate   = b.LastUpdatedDate.HasValue
                                ? new DateTimeOffset(
                                      DateTime.SpecifyKind(b.LastUpdatedDate.Value, DateTimeKind.Utc))
                                : null,
            IsActive          = b.IsActive
        };
    }

    private static WalletNFTBinding FromSurrealWalletBinding(SurrealWalletBinding s)
    {
        Dictionary<string, string> perms = new();
        if (s.AccessPermissions.HasValue)
        {
            try
            {
                var d = JsonSerializer.Deserialize<Dictionary<string, string>>(
                    s.AccessPermissions.Value.GetRawText(), SurrealJsonOptions.Default);
                if (d != null) perms = d;
            }
            catch { /* best-effort */ }
        }

        return new WalletNFTBinding
        {
            Id                = SurrealId.FromSurrealId(s.Id),
            WalletId          = SurrealId.FromSurrealId(s.WalletId),
            UserNFTId       = SurrealId.FromSurrealId(s.UserNftId),
            BindingType       = s.BindingType,
            AccessLevel       = s.AccessLevel,
            AccessPermissions = perms,
            CreatedDate       = s.CreatedDate.UtcDateTime,
            LastUpdatedDate   = s.LastUpdatedDate?.UtcDateTime,
            IsActive          = s.IsActive
        };
    }

    // ── Inline SurrealDB record types for binding tables ──────────────────────
    // These tables have no generated POCOs (not in the Mermaid schema).
    // They are SCHEMALESS (SurrealDB defaults) — adapters manage the shape.

    private sealed class SurrealHolonBinding : SurrealForge.Client.ISurrealRecord
    {
        public string SchemaName => HolonBindingTable;

        [JsonPropertyName("id")]
        public string Id { get; set; } = string.Empty;

        [JsonPropertyName("holon_id")]
        public string HolonId { get; set; } = string.Empty;

        [JsonPropertyName("user_nft_id")]
        public string UserNftId { get; set; } = string.Empty;

        [JsonPropertyName("role")]
        public string Role { get; set; } = string.Empty;

        [JsonPropertyName("permission_level")]
        public string? PermissionLevel { get; set; }

        [JsonPropertyName("permissions")]
        public JsonElement? Permissions { get; set; }

        [JsonPropertyName("created_date")]
        public DateTimeOffset CreatedDate { get; set; }

        [JsonPropertyName("last_updated_date")]
        public DateTimeOffset? LastUpdatedDate { get; set; }

        [JsonPropertyName("is_active")]
        public bool IsActive { get; set; } = true;
    }

    private sealed class SurrealWalletBinding : SurrealForge.Client.ISurrealRecord
    {
        public string SchemaName => WalletBindingTable;

        [JsonPropertyName("id")]
        public string Id { get; set; } = string.Empty;

        [JsonPropertyName("wallet_id")]
        public string WalletId { get; set; } = string.Empty;

        [JsonPropertyName("user_nft_id")]
        public string UserNftId { get; set; } = string.Empty;

        [JsonPropertyName("binding_type")]
        public string BindingType { get; set; } = string.Empty;

        [JsonPropertyName("access_level")]
        public string? AccessLevel { get; set; }

        [JsonPropertyName("access_permissions")]
        public JsonElement? AccessPermissions { get; set; }

        [JsonPropertyName("created_date")]
        public DateTimeOffset CreatedDate { get; set; }

        [JsonPropertyName("last_updated_date")]
        public DateTimeOffset? LastUpdatedDate { get; set; }

        [JsonPropertyName("is_active")]
        public bool IsActive { get; set; } = true;
    }
}
