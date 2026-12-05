using System.Text.Json;
using AZOA.WebAPI.Core;
using AZOA.WebAPI.Interfaces.Managers;
using AZOA.WebAPI.Interfaces.Stores;
using AZOA.WebAPI.Managers;
using AZOA.WebAPI.Models.Responses;
using AZOA.WebAPI.Persistence.SurrealDb.Models;
using AZOA.WebAPI.Services.NodeAdmin;
using SurrealForge.Client.Query;

namespace AZOA.WebAPI.Services.Custody;

/// <summary>Wire shape of one system custodial wallet; never carries key material.</summary>
public sealed record SystemCustodialWalletView(
    string Id, string Chain, string Address, string Label, string? Purpose, string Status, string CustodianAdminId, DateTimeOffset CreatedAt)
{
    /// <summary>True on the Simulated chain.</summary>
    public bool Simulated => SimulatedChainLabel.IsChain(Chain);
}

/// <summary>List envelope for <c>GET api/operator/custody/wallets</c>.</summary>
public sealed record SystemCustodialWalletList(IReadOnlyList<SystemCustodialWalletView> Items);

/// <summary>Answer of the archive action.</summary>
public sealed record SystemCustodialWalletArchived(string Id, string Status);

/// <summary>This node's custody posture as an operator sees it.</summary>
public sealed record CustodyStatusView(string CustodyMode, bool Available, string? Reason);

/// <summary>Create body.</summary>
public sealed record SystemCustodialWalletCreateRequest(string? Chain, string? Label, string? Purpose);

/// <summary>Relabel body; null leaves a field unchanged.</summary>
public sealed record SystemCustodialWalletUpdateRequest(string? Label, string? Purpose);

/// <summary>Custodian transfer body.</summary>
public sealed record SystemCustodialWalletTransferRequest(string? ToAdminId);

/// <summary>Who performed a custody action, as written to <c>node_admin_audit</c>.</summary>
public sealed record CustodyAuditContext(OperatorActor Actor, IReadOnlyList<string> Amr, string Ip, string RequestId);

/// <summary>Creates and manages platform-held wallets; see <c>Services/Custody/AGENTS.md</c> §system-wallets.</summary>
public sealed class SystemCustodialWalletService(
    ISurrealExecutor executor,
    IWalletManager wallets,
    IWalletStore walletStore,
    NodeAdminAuditLog audit,
    SurrealNodeAdminStore admins,
    NodeAdminPermissionResolver permissions,
    IConfiguration configuration,
    IHostEnvironment environment,
    TimeProvider clock,
    ILogger<SystemCustodialWalletService> logger)
{
    /// <summary>Owner of every system wallet row: no user has this id, so no user-scoped wallet read or reuse ever sees one.</summary>
    public static readonly Guid PlatformOwnerUserId = new("00000000-0000-0000-0000-0000000c057d");

    public const int MaxLabelLength = 80;
    public const int MaxPurposeLength = 280;
    private const int MaxRows = 500;

    public const string ActionCreate = "custody.wallet.create";
    public const string ActionRelabel = "custody.wallet.relabel";
    public const string ActionArchive = "custody.wallet.archive";
    public const string ActionTransferCustodian = "custody.wallet.transfer_custodian";

    /// <summary>The custody predicate's current answer.</summary>
    public CustodyStatusView Status()
    {
        var decision = CustodyModeResolver.Resolve(configuration, environment);
        return new(decision.ConfiguredMode, decision.Available, decision.UnavailableReason);
    }

    public async Task<AZOAResult<SystemCustodialWalletList>> ListAsync(string? status, CancellationToken ct)
    {
        if (status is not (null or SystemCustodialWallet.StatusActive or SystemCustodialWallet.StatusArchived))
            return NodeAdminResults.Fail<SystemCustodialWalletList>(NodeAdminErrorCodes.ValidationFailed, "status must be active or archived.");
        var query = status is null
            ? SurrealQuery<SystemCustodialWallet>.From().OrderBy(row => row.CreatedAt).Limit(MaxRows)
            : SurrealQuery<SystemCustodialWallet>.From().Where(row => row.Status == status).OrderBy(row => row.CreatedAt).Limit(MaxRows);
        var rows = await executor.QueryAsync<SystemCustodialWallet>(query, ct);
        return AZOAResult<SystemCustodialWalletList>.Success(new(rows.Select(View).ToArray()));
    }

    public async Task<AZOAResult<SystemCustodialWalletView>> CreateAsync(SystemCustodialWalletCreateRequest request, CustodyAuditContext context,
        CancellationToken ct)
    {
        // Answered before any audit or key work; the mint answers it again where the key is generated (OI-12).
        var custody = CustodyModeResolver.Resolve(configuration, environment);
        if (!custody.Available)
            return NodeAdminResults.Fail<SystemCustodialWalletView>(NodeAdminErrorCodes.CustodyDisabled, custody.UnavailableReason!);
        if (Custodian(context.Actor) is not { } custodian)
            return NodeAdminResults.Fail<SystemCustodialWalletView>(NodeAdminErrorCodes.PermissionDenied, "Only a named admin or the node operator can hold a system wallet.");
        var chain = WalletBootstrapIdentity.CanonicalChain(request.Chain);
        var label = NodeAdminViews.CleanText(request.Label, MaxLabelLength);
        var purpose = Optional(request.Purpose, MaxPurposeLength);
        if (chain is null || label.Length == 0)
            return NodeAdminResults.Fail<SystemCustodialWalletView>(NodeAdminErrorCodes.ValidationFailed, "A supported chain and a label are required.");

        var id = Guid.NewGuid();
        var target = Target(id);
        if (!await TryIntentAsync(context, ActionCreate, target, ct))
            return AuditUnavailable<SystemCustodialWalletView>();

        var minted = await wallets.MintSystemWalletAsync(id, chain, label, PlatformOwnerUserId, ct);
        if (minted.IsError || minted.Result is null)
        {
            var code = minted.Message?.StartsWith(WalletManager.WalletCustodyUnavailable, StringComparison.Ordinal) == true
                ? NodeAdminErrorCodes.CustodyDisabled : NodeAdminErrorCodes.ValidationFailed;
            await OutcomeAsync(context, ActionCreate, target, NodeAdminAuditLog.OutcomeFailed, new { code });
            return NodeAdminResults.Fail<SystemCustodialWalletView>(code, minted.Message ?? "The wallet could not be created.");
        }

        var now = clock.GetUtcNow();
        var row = new SystemCustodialWallet
        {
            Id = id.ToString("N"), Chain = chain, Address = minted.Result.Address, Label = label, Purpose = purpose,
            Status = SystemCustodialWallet.StatusActive, CustodianAdminId = custodian, CreatedAt = now, UpdatedAt = now,
        };
        try
        {
            (await executor.ExecuteAsync(SurrealWriter.Create(row), ct)).EnsureAllOk();
        }
        catch (Exception)
        {
            // Compensate on any failure (incl. cancellation): a key row without its metadata row would be held but invisible to every operator.
            await walletStore.DeleteAsync(id, CancellationToken.None);
            await OutcomeAsync(context, ActionCreate, target, NodeAdminAuditLog.OutcomeFailed, new { code = "METADATA_WRITE_FAILED" });
            throw;
        }
        await OutcomeAsync(context, ActionCreate, target, NodeAdminAuditLog.OutcomeOk,
            new { walletId = id.ToString("D"), chain, address = row.Address, label, custodianAdminId = custodian });
        return AZOAResult<SystemCustodialWalletView>.Success(View(row));
    }

    public async Task<AZOAResult<SystemCustodialWalletView>> RelabelAsync(Guid id, SystemCustodialWalletUpdateRequest request,
        CustodyAuditContext context, CancellationToken ct)
    {
        var label = request.Label is null ? null : NodeAdminViews.CleanText(request.Label, MaxLabelLength);
        if (label is { Length: 0 } || (request.Label is null && request.Purpose is null))
            return NodeAdminResults.Fail<SystemCustodialWalletView>(NodeAdminErrorCodes.ValidationFailed, "Provide a non-empty label or a purpose.");
        var purpose = request.Purpose is null ? null : Optional(request.Purpose, MaxPurposeLength);
        return await MutateAsync(id, context, ActionRelabel, current => current with
        {
            Label = label ?? current.Label,
            Purpose = request.Purpose is null ? current.Purpose : purpose,
        }, current => new { from = new { current.Label, current.Purpose }, to = new { label, purpose } }, ct);
    }

    public async Task<AZOAResult<SystemCustodialWalletArchived>> ArchiveAsync(Guid id, CustodyAuditContext context, CancellationToken ct)
    {
        var result = await MutateAsync(id, context, ActionArchive, current => current with { Status = SystemCustodialWallet.StatusArchived },
            _ => new { status = SystemCustodialWallet.StatusArchived }, ct);
        return result.IsError || result.Result is null
            ? NodeAdminResults.Fail<SystemCustodialWalletArchived>(result.Code ?? NodeAdminErrorCodes.Conflict, result.Message ?? "Not archived.")
            : AZOAResult<SystemCustodialWalletArchived>.Success(new(result.Result.Id, result.Result.Status));
    }

    public async Task<AZOAResult<SystemCustodialWalletView>> TransferCustodianAsync(Guid id, SystemCustodialWalletTransferRequest request,
        CustodyAuditContext context, CancellationToken ct)
    {
        if (!Guid.TryParse(request.ToAdminId, out var toAdmin) || toAdmin == Guid.Empty)
            return NodeAdminResults.Fail<SystemCustodialWalletView>(NodeAdminErrorCodes.ValidationFailed, "toAdminId must be an admin id.");
        var admin = await admins.GetAdminAsync(toAdmin.ToString("N"), ct);
        if (admin is null)
            return NodeAdminResults.Fail<SystemCustodialWalletView>(NodeAdminErrorCodes.NotFound, "No such admin.");
        var snapshot = await permissions.SnapshotAsync(admins, ct);
        if (!snapshot.EffectivePermissions(admin).Contains(NodeAdminPermissions.CustodyWalletsManage))
            return NodeAdminResults.Fail<SystemCustodialWalletView>(NodeAdminErrorCodes.ValidationFailed,
                "The new custodian must be an active admin holding custody.wallets.manage.");
        var to = toAdmin.ToString("D");
        // Only the current custodian or a node-owner (break-glass) may reassign.
        var wallet = await executor.QuerySingleAsync<SystemCustodialWallet>(SurrealQuery<SystemCustodialWallet>.Key(id.ToString("N")), ct);
        if (wallet is not null && !await MayReassignAsync(context.Actor, wallet.CustodianAdminId, snapshot, ct))
            return NodeAdminResults.Fail<SystemCustodialWalletView>(NodeAdminErrorCodes.PermissionDenied, "Only the wallet's current custodian or a node-owner can transfer it.");
        return await MutateAsync(id, context, ActionTransferCustodian, current => current with { CustodianAdminId = to },
            current => new { from = current.CustodianAdminId, to }, ct);
    }

    private async Task<bool> MayReassignAsync(OperatorActor actor, string custodianAdminId, NodeAdminRoleSnapshot snapshot, CancellationToken ct)
    {
        if (actor.Kind == OperatorActorKind.Legacy) return true;
        if (actor.Kind != OperatorActorKind.Admin) return false;
        if (string.Equals(Custodian(actor), custodianAdminId, StringComparison.Ordinal)) return true;
        var self = await admins.GetAdminAsync(actor.AdminId!.Value.ToString("N"), ct);
        return self is not null && NodeAdminPermissions.IsOwnerEquivalent(snapshot.EffectivePermissions(self));
    }

    /// <summary>Snapshot of the mutable fields one CAS write compares and sets.</summary>
    private sealed record Mutable(string Label, string? Purpose, string Status, string CustodianAdminId);

    // Optimistic concurrency: the write CASes on the revision it read; active rows only.
    private async Task<AZOAResult<SystemCustodialWalletView>> MutateAsync(Guid id, CustodyAuditContext context, string action,
        Func<Mutable, Mutable> change, Func<Mutable, object> detail, CancellationToken ct)
    {
        var recordId = id.ToString("N");
        var current = await executor.QuerySingleAsync<SystemCustodialWallet>(SurrealQuery<SystemCustodialWallet>.Key(recordId), ct);
        if (current is null)
            return NodeAdminResults.Fail<SystemCustodialWalletView>(NodeAdminErrorCodes.NotFound, "No such system wallet.");
        if (current.Status != SystemCustodialWallet.StatusActive)
            return NodeAdminResults.Fail<SystemCustodialWalletView>(NodeAdminErrorCodes.Conflict, "An archived system wallet cannot be changed.");
        var before = new Mutable(current.Label, current.Purpose, current.Status, current.CustodianAdminId);
        var after = change(before);
        var target = Target(id);
        if (!await TryIntentAsync(context, action, target, ct))
            return AuditUnavailable<SystemCustodialWalletView>();

        var revision = current.Revision;
        var update = SurrealWriter.UpdateOnly<SystemCustodialWallet>(recordId)
            .Where(row => row.Revision == revision && row.Status == SystemCustodialWallet.StatusActive)
            .Set(row => row.Label, after.Label).Set(row => row.Status, after.Status)
            .Set(row => row.CustodianAdminId, after.CustodianAdminId).Set(row => row.Revision, revision + 1)
            .Set(row => row.UpdatedAt, clock.GetUtcNow());
        // Set rejects null; an absent purpose is Unset.
        update = after.Purpose is null ? update.Unset(row => row.Purpose) : update.Set(row => row.Purpose, after.Purpose);
        var response = await executor.ExecuteAsync(update.Build(), ct);
        response.EnsureAllOk();
        var updated = response.GetValues<SystemCustodialWallet>(0).SingleOrDefault();
        if (updated is null)
        {
            await OutcomeAsync(context, action, target, NodeAdminAuditLog.OutcomeFailed, new { code = NodeAdminErrorCodes.Conflict });
            return NodeAdminResults.Fail<SystemCustodialWalletView>(NodeAdminErrorCodes.Conflict, "The wallet changed concurrently; re-read and retry.");
        }
        await OutcomeAsync(context, action, target, NodeAdminAuditLog.OutcomeOk, new { walletId = id.ToString("D"), change = detail(before) });
        return AZOAResult<SystemCustodialWalletView>.Success(View(updated));
    }

    /// <summary>Wire custodian of an actor: admin id (D) or <c>legacy-operator</c>; root never holds wallets (M3).</summary>
    private static string? Custodian(OperatorActor actor) => actor.Kind switch
    {
        OperatorActorKind.Admin => actor.AdminId!.Value.ToString("D"),
        OperatorActorKind.Legacy => OperatorActor.LegacyAuditActor,
        _ => null,
    };

    private static string Target(Guid id) => $"system_wallet:{id:D}";

    private static string? Optional(string? value, int maxLength)
    {
        var cleaned = NodeAdminViews.CleanText(value, maxLength);
        return cleaned.Length == 0 ? null : cleaned;
    }

    private static SystemCustodialWalletView View(SystemCustodialWallet row)
        => new(Guid.ParseExact(row.Id, "N").ToString("D"), row.Chain, row.Address, row.Label, row.Purpose, row.Status, row.CustodianAdminId, row.CreatedAt);

    private static AZOAResult<T> AuditUnavailable<T>()
        => NodeAdminResults.Fail<T>(NodeAdminErrorCodes.AuditUnavailable, "The audit trail is unavailable, so this change was not made.");

    private async Task<bool> TryIntentAsync(CustodyAuditContext context, string action, string target, CancellationToken ct)
    {
        try
        {
            await audit.AppendAsync(Entry(context, action, target, NodeAdminAuditLog.OutcomeIntent, string.Empty), ct);
            return true;
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            logger.LogError(exception, "Custody audit intent could not be written; refusing {Action} on {Target}", action, target);
            return false;
        }
    }

    // The change is committed; an outcome-row outage is logged, never turned into a refusal (Services/NodeAdmin/AGENTS.md §audit).
    private async Task OutcomeAsync(CustodyAuditContext context, string action, string target, string outcome, object detail)
    {
        try
        {
            await audit.AppendAsync(Entry(context, action, target, outcome, JsonSerializer.Serialize(detail)), CancellationToken.None);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            logger.LogError(exception, "Custody audit outcome could not be written for {Action} on {Target} ({Outcome})", action, target, outcome);
        }
    }

    private static NodeAdminAuditEntry Entry(CustodyAuditContext context, string action, string target, string outcome, string detail)
        => new(context.Actor.AuditActor, context.Amr, action, target, outcome, detail, context.Ip, context.RequestId);
}
