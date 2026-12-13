using System.Globalization;
using System.Text.Json;
using AZOA.WebAPI.Core.Surreal;
using AZOA.WebAPI.Interfaces;
using AZOA.WebAPI.Models.Blockchain;
using AZOA.WebAPI.Models.Responses;
using AZOA.WebAPI.Models.Signing;
using AZOA.WebAPI.Persistence.SurrealDb.Models;
using SurrealForge.Client;
using SurrealForge.Client.Query;

namespace AZOA.WebAPI.Services.Fungible;

/// <summary>Single genesis confirm (preview → confirm → verify); see Services/Fungible/AGENTS.md §genesis-single-confirm.</summary>
public sealed partial class FungibleCreationService
{
    /// <summary>Oldest operator session the confirm accepts; with <see cref="PreSubmitBudget"/> it stays inside the genesis fence's 10-minute window.</summary>
    private static readonly TimeSpan ConfirmSessionFreshness = TimeSpan.FromMinutes(8);

    /// <summary>Upper bound on authorize → quote → prepare → submit, so the fence's auth-time check cannot re-trip mid-flight.</summary>
    private static readonly TimeSpan PreSubmitBudget = TimeSpan.FromSeconds(90);

    private const int ConfirmationPolls = 15;
    private static readonly TimeSpan ConfirmationPollInterval = TimeSpan.FromSeconds(2);

    /// <inheritdoc/>
    public async Task<AZOAResult<FungibleCreationPreview>> PreviewGenesisAsync(string id, Guid actor, CancellationToken ct = default)
    {
        var row = await store.GetAsync(id, ct);
        if (!Matches(row, actor, null) || JsonSerializer.Deserialize<FungibleCreationCommand>(row!.RequestJson)?.GenesisAuthority is null)
            return AZOAResult<FungibleCreationPreview>.Failure("Genesis operation was not found.");
        var intent = JsonSerializer.Deserialize<FungibleCreationIntent>(row.IntentJson)!;
        var module = Module(intent);
        return module is null ? AZOAResult<FungibleCreationPreview>.Failure("The bound genesis provider is unavailable.")
            : await module.SimulateFungibleCreationAsync(intent with { Quote = null }, ct);
    }

    /// <inheritdoc/>
    public async Task<AZOAResult<FungibleCreationView>> ConfirmGenesisAsync(string id, FungibleGenesisConfirmRequest request,
        SigningCredentialWitness credential, CancellationToken ct = default)
        => LogFailure("ConfirmGenesis", id, await ConfirmGenesisCoreAsync(id, request, credential, ct));

    private async Task<AZOAResult<FungibleCreationView>> ConfirmGenesisCoreAsync(string id, FungibleGenesisConfirmRequest request,
        SigningCredentialWitness credential, CancellationToken ct)
    {
        var actor = credential.ActorUserId;
        var row = await store.GetAsync(id, ct);
        var command = row is null ? null : JsonSerializer.Deserialize<FungibleCreationCommand>(row.RequestJson);
        if (!Matches(row, actor, null) || command?.GenesisAuthority is null) return AZOAResult<FungibleCreationView>.Failure("Genesis operation was not found.");
        if (!request.ConfirmIrreversible || request.RequestId == Guid.Empty || request.Version < 0)
            return Refuse(GenesisConfirmCodes.InvalidRequest, "Confirm the irreversible creation with a request id and the displayed version.");
        if (request.ExpectedTotalBaseUnits != command.Intent.TotalBaseUnits
            || !string.Equals(request.ExpectedNetwork, command.Intent.Network.ToString(), StringComparison.OrdinalIgnoreCase))
            return Refuse(GenesisConfirmCodes.DefinitionMismatch, "The retyped total or network differs from the frozen genesis definition.");
        if (row!.State is "Completed" or "AttachmentPending" or "Cancelled" or "FailedNoEffect") return Result(row);
        var intent = JsonSerializer.Deserialize<FungibleCreationIntent>(row.IntentJson)!;
        if (!HasGenesisReplayGuard(intent))
            return Refuse(GenesisConfirmCodes.ReplayGuardMissing, "This legacy claim has no replay key or fee cap; discard it and claim again.");

        // The one session check: authority is proven at the start, never mid-value-move.
        if (!await IsFreshOperatorSessionAsync(credential, ct))
            return Refuse(GenesisConfirmCodes.StaleOperatorSession, "Sign in again, then retry.");
        if (row.State == "AwaitingConsent" && row.Version != request.Version)
            return Refuse(GenesisConfirmCodes.VersionChanged, "The operation version changed; reload and retry.");
        var module = Module(intent);
        if (module is null) return AZOAResult<FungibleCreationView>.Failure("The bound genesis provider is unavailable.");

        using var budget = CancellationTokenSource.CreateLinkedTokenSource(ct);
        budget.CancelAfter(PreSubmitBudget);
        try
        {
            // Dedupe is read-only and runs first, so a Pending or NeedsOperator refusal writes nothing.
            FungibleCreationObservation? found = null;
            if (row.State is "AwaitingConsent" or "Admitted" or "Preparing" && row.PreparedJson is null)
            {
                found = await FindPriorCreationAsync(row, intent, module, budget.Token);
                if (found.Verdict is not ("Absent" or "Confirmed"))
                    return found.Verdict == "Pending"
                        ? Refuse(GenesisConfirmCodes.LookupPending, "A prior attempt may still land; retry once the indexer passes its validity window.")
                        : Refuse(GenesisConfirmCodes.LookupNeedsOperator, "The replay-key lookup was inconclusive; reconcile the chain history before retrying.");
            }
            if (row.State is "AwaitingConsent" or "Admitted" or "Preparing" or "Prepared")
            {
                var bound = await BindConfirmAuthorityAsync(row, command, credential, request, budget.Token);
                if (bound.IsError || bound.Result is null) return Refuse(bound.Code ?? GenesisConfirmCodes.VersionChanged, bound.Message);
                row = bound.Result;
            }
            if (row.State == "AwaitingConsent")
            {
                var accepted = await AcceptFreshQuoteAsync(row, intent, budget.Token);
                if (accepted.IsError || accepted.Result is null) return Refuse(accepted.Code ?? GenesisConfirmCodes.VersionChanged, accepted.Message);
                row = accepted.Result;
            }
            if (found?.Verdict == "Confirmed")
            {
                // Already on chain under this replay key: record it (completion needs the accepted quote above) and never sign.
                if (await store.RecordReplayConfirmedAsync(row, found, ct) is null)
                    return Refuse(GenesisConfirmCodes.VersionChanged, "The operation changed while recording the found creation; retry.");
                return await AdvanceAsync(id, actor, null, false, ct);
            }
            var advanced = await AdvanceAsync(id, actor, null, true, budget.Token);
            return await AwaitConfirmationAsync(advanced, id, actor, ct);
        }
        catch (OperationCanceledException) when (budget.IsCancellationRequested && !ct.IsCancellationRequested)
        {
            var current = await GetAsync(id, actor, null, ct);
            return current.IsError || current.Result is null ? current
                : AZOAResult<FungibleCreationView>.Success(current.Result with { Detail = "Still in progress; repeat the confirm with the same request id to resume." });
        }
    }

    /// <summary>True when the operation's intent carries both genesis guards: the replay key and the native fee cap.</summary>
    private static bool HasGenesisReplayGuard(FungibleCreationIntent intent)
        => intent.ReplayKeyHex is not null && intent.MaxNetworkFeeBaseUnits is not null;

    /// <summary>Checks the caller's node-operator session once, in-process and against the live genesis fence.</summary>
    private async Task<bool> IsFreshOperatorSessionAsync(SigningCredentialWitness credential, CancellationToken ct)
    {
        var age = DateTimeOffset.UtcNow - (credential.IssuedAt ?? DateTimeOffset.MinValue);
        if (age > ConfirmSessionFreshness || age < TimeSpan.FromMinutes(-1)) return false;
        var fence = PlatformGenesisFence.Operator(credential); // null unless the actual node-operator credential
        if (fence is null) return false;
        try
        {
            (await executor.ExecuteAsync(SurrealQuery.Combine([SurrealQuery.Of("BEGIN"), .. fence, SurrealQuery.Of("COMMIT")]), ct)).EnsureAllOk();
            return true;
        }
        catch (SurrealStatementException) { return false; }
    }

    /// <summary>Replay-key lookup over every prior signed attempt; only "Absent" lets a new transaction be prepared.</summary>
    private static async Task<FungibleCreationObservation> FindPriorCreationAsync(FungibleCreationOperation row, FungibleCreationIntent intent,
        IFungibleCreationModule module, CancellationToken ct)
    {
        var attempts = JsonSerializer.Deserialize<List<FungibleCreationGeneration>>(row.HistoryJson)!
            .Select(generation => JsonSerializer.Deserialize<PreparedFungibleCreation>(generation.PreparedJson)!).ToList();
        // No signed attempt means nothing can land, so round 0 bounds the window; an attempt without a validity bound leaves it unknown (never Absent).
        ulong? priorLastValid = 0;
        foreach (var attempt in attempts)
            priorLastValid = priorLastValid is { } highest && ulong.TryParse(attempt.ValidUntilPosition, NumberStyles.None, CultureInfo.InvariantCulture, out var until)
                ? Math.Max(highest, until) : null;
        var lookupIntent = attempts.LastOrDefault()?.Intent ?? intent;
        var found = await module.FindFungibleCreationByReplayKeyAsync(lookupIntent with { Quote = null }, priorLastValid, ct);
        return found.IsError || found.Result is null ? new("NeedsOperator", "", "", EvidenceJson: found.Message) : found.Result;
    }

    /// <summary>Binds the fresh operator credential as the operation's current authority; idempotent per request id and version.</summary>
    private async Task<AZOAResult<FungibleCreationOperation>> BindConfirmAuthorityAsync(FungibleCreationOperation row, FungibleCreationCommand command,
        SigningCredentialWitness credential, FungibleGenesisConfirmRequest request, CancellationToken ct)
    {
        var bound = await BindCurrentAuthorityAsync(command, credential, ct);
        if (bound.IsError || bound.Result is null) return AZOAResult<FungibleCreationOperation>.Failure(bound.Message);
        var intentHash = FungibleCreationIdentity.IntentHash(JsonSerializer.Deserialize<FungibleCreationIntent>(row.IntentJson)!);
        var audit = new FungibleCreationAuthorization
        {
            Id = CanonicalJson.Hash(new { Domain = "fungible-genesis-confirm-v1", row.Id, request.RequestId, row.Version })[..32],
            OperationId = row.Id, ActorId = row.ActorUserId, TenantId = null, ExpectedVersion = row.Version,
            RequestHash = CanonicalJson.Hash(new { row.Id, credential.ActorUserId, row.Version, IntentHash = intentHash }),
            IntentHash = intentHash, AuthorityJson = bound.Result,
            PreparedHash = row.PreparedJson is null ? null : CanonicalJson.HashCanonical(row.PreparedJson), CreatedAt = DateTimeOffset.UtcNow,
        };
        var authorized = await store.AuthorizeAsync(row, audit, ct);
        return authorized is null
            ? AZOAResult<FungibleCreationOperation>.FailureWithCode("Current authority or the operation version changed.", GenesisConfirmCodes.VersionChanged)
            : AZOAResult<FungibleCreationOperation>.Success(authorized);
    }

    /// <summary>Quotes and accepts in the same flow, so the quote's 10-minute expiry never races the operator; the chain validity window is the real bound.</summary>
    private async Task<AZOAResult<FungibleCreationOperation>> AcceptFreshQuoteAsync(FungibleCreationOperation row, FungibleCreationIntent intent, CancellationToken ct)
    {
        var fresh = await FetchFreshQuoteAsync(row, ct);
        if (fresh.IsError || fresh.Result is null) return AZOAResult<FungibleCreationOperation>.Failure(fresh.Message);
        if (fresh.Result.Quote.PayerAddress != intent.CreatorAddress)
            return AZOAResult<FungibleCreationOperation>.FailureWithCode("The quote payer is not the genesis reserve.", FungibleAuthorizeAcceptCodes.PayerMismatch);
        var offered = await store.SetQuoteAsync(row, JsonSerializer.Serialize(fresh.Result.Quote), false, fresh.Result.Policy, ct);
        var accepted = offered?.OfferedQuoteJson is null ? null : await store.SetQuoteAsync(offered, offered.OfferedQuoteJson, true, fresh.Result.Policy, ct);
        return accepted is null
            ? AZOAResult<FungibleCreationOperation>.FailureWithCode("The operation changed before the quote was accepted.", GenesisConfirmCodes.VersionChanged)
            : AZOAResult<FungibleCreationOperation>.Success(accepted);
    }

    /// <summary>Bounded wait: polls a submitted creation until the provider's indexer evidence confirms (and completes) it or the polls run out.</summary>
    private async Task<AZOAResult<FungibleCreationView>> AwaitConfirmationAsync(AZOAResult<FungibleCreationView> current, string id, Guid actor, CancellationToken ct)
    {
        for (var poll = 0; poll < ConfirmationPolls && !current.IsError && current.Result?.State == "Submitted"; poll++)
        {
            if (poll > 0) await Task.Delay(ConfirmationPollInterval, ct);
            current = await AdvanceAsync(id, actor, null, false, ct);
        }
        return current;
    }
}
