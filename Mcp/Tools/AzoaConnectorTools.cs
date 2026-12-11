using System.ComponentModel;
using System.Security.Claims;
using System.Text.Json;
using System.Text.Json.Serialization;
using AZOA.WebAPI.Interfaces.Managers;
using AZOA.WebAPI.Interfaces.Stores;
using AZOA.WebAPI.Models.Actions;
using AZOA.WebAPI.Models.Oidc;
using AZOA.WebAPI.Models.Requests;
using AZOA.WebAPI.Services.Actions;
using AZOA.WebAPI.Services.Auth;
using AZOA.WebAPI.Services.DeveloperAccess;
using AZOA.WebAPI.Services.McpConnector;
using AZOA.WebAPI.Services.Notifications;
using AZOA.WebAPI.Services.OperatorAttestation;
using AZOA.WebAPI.Services.Signing;
using Microsoft.Extensions.Options;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace AZOA.WebAPI.Mcp.Tools;

/// <summary>
/// The connector's tools: eight reads and three confirmed writes. Every handler acts in-process as the member named by the
/// validated <c>mcp_access</c> principal; no token is ever forwarded. See Mcp/AGENTS.md §tools.
/// </summary>
[McpServerToolType]
public sealed class AzoaConnectorTools
{
    private const int MaxResultChars = 20_000;
    private const int PublishesPerGrantPerDay = 10;
    private static readonly System.Text.RegularExpressions.Regex IdempotencyKeyPattern = new("^[A-Za-z0-9._:-]{1,200}$");
    private static readonly JsonSerializerOptions Output = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Converters = { new JsonStringEnumConverter() },
    };

    [McpServerTool(Name = "whoami", Title = "Who am I", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = false)]
    [Description("The signed-in member, the scopes this connection holds, when it expires and whether the node is a test network.")]
    public static async Task<CallToolResult> WhoAmI(RequestContext<CallToolRequestParams> context, CancellationToken ct)
    {
        var caller = Caller(context);
        var services = Services(context);
        if (caller.Missing(McpClaims.ScopeRead) is { } refused) return refused;
        var user = (await services.GetRequiredService<AZOA.WebAPI.Interfaces.Stores.IUserStore>().GetByIdAsync(caller.UserId, ct)).Result;
        var grant = await services.GetRequiredService<IMcpGrantStore>().GetGrantAsync(caller.GrantId, ct);
        var posture = OperatorAttestationPosture.Evaluate(services.GetRequiredService<IConfiguration>());
        // Only what a third-party tool should know: a per-client id, a display name and the dApp role. No email, internal id,
        // KYC state or wallet address; anything more needs its own scope (Services/McpConnector/AGENTS.md §whoami).
        return Ok(new
        {
            memberId = caller.Subject,
            dappRole = user?.DappRole,
            untrusted_server_text = new { displayName = user?.Username },
            scopes = caller.Scopes.Order(StringComparer.Ordinal),
            client = grant is null ? null : new { name = McpClientRules.CleanName(grant.ClientName), host = grant.ClientHost },
            connectionExpiresAt = grant?.ExpiresAt,
            accessTokenExpiresAt = caller.ExpiresAt,
            testNetwork = posture.Allowed,
        });
    }

    [McpServerTool(Name = "list_templates", Title = "List workflow templates", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = false)]
    [Description("The built-in workflow templates; with an id, one template including its exact create payload.")]
    public static CallToolResult ListTemplates(RequestContext<CallToolRequestParams> context,
        [Description("Template id, e.g. invoice-and-payment.")] string? id = null)
    {
        if (Caller(context).Missing(McpClaims.ScopeRead) is { } refused) return refused;
        var templates = Services(context).GetRequiredService<McpSkillLibrary>().Templates.EnumerateArray().ToList();
        if (id is null)
            return Ok(templates.Select(template => new
            {
                id = template.GetProperty("id").GetString(),
                name = template.GetProperty("name").GetString(),
                outcome = template.GetProperty("outcome").GetString(),
                complexity = template.GetProperty("complexity").GetString(),
                rules = template.GetProperty("rules"),
            }));
        var found = templates.FirstOrDefault(template => template.GetProperty("id").GetString() == id);
        return found.ValueKind == JsonValueKind.Undefined ? Refuse($"No template \"{Clip(id, 60)}\". list_templates without an id lists them.") : Ok(found);
    }

    [McpServerTool(Name = "validate_workflow", Title = "Check a workflow draft", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = false)]
    [Description("Runs the publish checks on a workflow without saving or publishing it. Pass body (a create payload) or actionId (one of your drafts).")]
    public static async Task<CallToolResult> ValidateWorkflow(RequestContext<CallToolRequestParams> context,
        [Description("Workflow create payload: name, nodes, edges.")] JsonElement? body = null,
        [Description("An existing draft of yours.")] Guid? actionId = null,
        CancellationToken ct = default)
    {
        var caller = Caller(context);
        if (caller.Missing(McpClaims.ScopeRead) is { } refused) return refused;
        var manager = Services(context).GetRequiredService<IActionManager>();
        AZOA.WebAPI.Models.Responses.AZOAResult<bool> checkedGraph;
        if (body is { ValueKind: JsonValueKind.Object } payload)
        {
            if (ReadModel(context, payload) is not { } model) return Refuse("body is not a workflow create payload (name, nodes, edges).");
            checkedGraph = manager.CheckPublishGraph(model, caller.UserId);
        }
        else if (actionId is { } id) checkedGraph = await manager.CheckPublishGraphAsync(id, caller.UserId);
        else return Refuse("Pass body or actionId.");
        return checkedGraph.IsError
            ? Ok(new { valid = false, untrusted_server_text = checkedGraph.Message })
            : Ok(new { valid = true, note = "The graph passes the publish checks. Nothing was saved." });
    }

    [McpServerTool(Name = "preview_workflow", Title = "Preview a workflow run", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = false)]
    [Description("What starting a published workflow would do, and its published version hash (the previewHash run_workflow needs).")]
    public static async Task<CallToolResult> PreviewWorkflow(RequestContext<CallToolRequestParams> context,
        [Description("The workflow.")] Guid actionId, CancellationToken ct = default)
    {
        var caller = Caller(context);
        if (caller.Missing(McpClaims.ScopeRead) is { } refused) return refused;
        var manifest = await Services(context).GetRequiredService<IActionManager>().PreviewRunAsync(actionId, caller.UserId);
        if (manifest.IsError || manifest.Result is null) return Refuse("Not available.", manifest.Message);
        return Ok(new
        {
            previewHash = manifest.Result.PublishedVersionHash,
            untrusted_server_text = manifest.Result,
            note = manifest.Result.PublishedVersionHash is null ? "No published version yet: publish the workflow before running it." : null,
        });
    }

    [McpServerTool(Name = "read_run", Title = "Read a run", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = false)]
    [Description("A run's status and, by default, each step's outcome.")]
    public static async Task<CallToolResult> ReadRun(RequestContext<CallToolRequestParams> context,
        [Description("The run.")] Guid runId, [Description("Default true.")] bool includeSteps = true, CancellationToken ct = default)
    {
        var caller = Caller(context);
        if (caller.Missing(McpClaims.ScopeRead) is { } refused) return refused;
        var manager = Services(context).GetRequiredService<IActionManager>();
        var run = await manager.GetRunAsync(runId, caller.UserId);
        // The assistant sees only runs started on its own connection (same member AND same grant).
        if (run.IsError || run.Result is null || !OnThisConnection(run.Result, caller)) return Refuse("Run not found.");
        var waiting = await WaitingForMemberAsync(context, runId, ct);
        if (!includeSteps) return Ok(new { run = Project(run.Result), waitingForMember = waiting });
        var state = await manager.GetExecutionStateAsync(runId, caller.UserId);
        return Ok(new { run = Project(run.Result), waitingForMember = waiting, untrusted_server_text = new { steps = Steps(state.Result) } });
    }

    [McpServerTool(Name = "list_my_workflows", Title = "List your workflows", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = false)]
    [Description("Lists your workflow definitions (drafts and published) with ids, status, and node counts.")]
    public static Task<CallToolResult> ListMyWorkflows(RequestContext<CallToolRequestParams> context,
        [Description("Maximum items to return (1-50, default 20).")] int limit = 20,
        CancellationToken ct = default)
        => ListMyWorkflowsCoreAsync(Caller(context), Services(context).GetRequiredService<IActionStore>(), limit, ct);

    internal static async Task<CallToolResult> ListMyWorkflowsCoreAsync(
        McpCaller caller,
        IActionStore store,
        int limit,
        CancellationToken ct)
    {
        if (caller.Missing(McpClaims.ScopeRead) is { } refused) return refused;
        var capped = Math.Clamp(limit, 1, 50);
        var res = await store.GetActionsByUserAsync(caller.UserId, ct);
        if (res.IsError || res.Result is null) return Refuse("Could not load workflows.", res.Message);

        var items = res.Result
            .OrderByDescending(w => w.CreatedDate)
            .Take(capped)
            .Select(w => new
            {
                actionId = w.Id,
                status = w.Status.ToString(),
                isPublic = w.IsPublic,
                publishedVersionHash = w.PublishedVersionHash,
                nodeCount = w.Nodes.Count,
                createdDate = w.CreatedDate,
                untrusted_server_text = new { name = w.Name, description = w.Description },
            })
            .ToList();
        return Ok(new { count = items.Count, workflows = items });
    }

    [McpServerTool(Name = "list_my_runs", Title = "List your workflow runs", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = false)]
    [Description("Lists your recent personal workflow runs, newest first, optionally filtered to one actionId.")]
    public static Task<CallToolResult> ListMyRuns(RequestContext<CallToolRequestParams> context,
        [Description("Optional workflow filter.")] Guid? actionId = null,
        [Description("Maximum items to return (1-50, default 20).")] int limit = 20,
        CancellationToken ct = default)
        => ListMyRunsCoreAsync(Caller(context), Services(context).GetRequiredService<IActionRunStore>(), actionId, limit, ct);

    internal static async Task<CallToolResult> ListMyRunsCoreAsync(
        McpCaller caller,
        IActionRunStore store,
        Guid? actionId,
        int limit,
        CancellationToken ct)
    {
        if (caller.Missing(McpClaims.ScopeRead) is { } refused) return refused;
        var capped = Math.Clamp(limit, 1, 50);
        var res = await store.GetByUserIdAsync(caller.UserId, ct);
        if (res.IsError || res.Result is null) return Refuse("Could not load workflow runs.", res.Message);

        var filtered = res.Result
            .Where(r => OnThisConnection(r, caller) && r.ActingTenantId is null && (actionId is null || r.ActionId == actionId.Value))
            .OrderByDescending(r => r.StartedAt)
            .Take(capped)
            .Select(r => new
            {
                run = Project(r),
                untrusted_server_text = string.IsNullOrWhiteSpace(r.FailReason) ? null : new { failReason = Clip(r.FailReason, 500) },
            })
            .ToList();
        return Ok(new { count = filtered.Count, runs = filtered });
    }

    [McpServerTool(Name = "get_notification_channels", Title = "Notification channels posture", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = false)]
    [Description("Your AZOA notification preferences (email/push opt-ins and UTC quiet hours) plus channel availability; omits push endpoints and keys.")]
    public static Task<CallToolResult> GetNotificationChannels(RequestContext<CallToolRequestParams> context, CancellationToken ct = default)
    {
        var services = Services(context);
        return GetNotificationChannelsCoreAsync(
            Caller(context),
            services.GetRequiredService<INotificationChannelStore>(),
            services.GetRequiredService<IOutboundEmailSender>(),
            services.GetRequiredService<WebPushOptions>(),
            ct);
    }

    internal static async Task<CallToolResult> GetNotificationChannelsCoreAsync(
        McpCaller caller,
        INotificationChannelStore store,
        IOutboundEmailSender emailSender,
        WebPushOptions webPushOptions,
        CancellationToken ct)
    {
        if (caller.Missing(McpClaims.ScopeRead) is { } refused) return refused;
        var prefs = await store.GetPreferencesAsync(caller.UserId, ct);
        var subs = await store.ListPushSubscriptionsAsync(caller.UserId, ct);

        return Ok(new
        {
            emailConfigured = emailSender.SendsMail,
            emailProvider = emailSender.ProviderName,
            webPushConfigured = webPushOptions.IsConfigured,
            registeredPushDeviceCount = subs.Count,
            preferences = new
            {
                emailEnabled = prefs.EmailEnabled,
                webPushEnabled = prefs.WebPushEnabled,
                securityAlertsEmail = prefs.SecurityAlertsEmail,
                workflowUpdatesPush = prefs.WorkflowUpdatesPush,
                quietHoursStartUtc = prefs.QuietHoursStartUtc,
                quietHoursEndUtc = prefs.QuietHoursEndUtc,
                updatedAt = prefs.UpdatedAt,
            },
        });
    }

    /// <summary>A run started under this caller's member and grant; anything else is invisible to the connector.</summary>
    private static bool OnThisConnection(ActionRun run, McpCaller caller)
        => run.UserId == caller.UserId && ActionStepPolicy.DelegatedGrantOf(run) == caller.GrantId;

    /// <summary>What an assistant may see of a run: no internal ids, tenant, origin or definition snapshot.</summary>
    private static object Project(ActionRun run) => new { runId = run.Id, workflowId = run.ActionId, status = run.Status.ToString(), startedAt = run.StartedAt, endedAt = run.EndedAt };

    private static object[] Steps(ActionExecutionState? state)
        => state?.NodeExecutions.Select(ActionNodeOutputProjection.ToPublic).Select(step => (object)new
        {
            stepId = step.NodeId, state = step.State.ToString(), output = step.Output, error = step.Error, txHash = step.TxHash,
        }).ToArray() ?? [];

    [McpServerTool(Name = "publish_workflow", Title = "Publish a workflow", ReadOnly = false, Destructive = true, Idempotent = false, OpenWorld = false)]
    [Description("Publishes one of your drafts (actionId), or saves a new draft from body and publishes it. The member confirms in the client when it can ask; otherwise agreed must be true and the result records that the assistant confirmed.")]
    public static async Task<CallToolResult> PublishWorkflow(RequestContext<CallToolRequestParams> context,
        [Description("The draft to publish.")] Guid? actionId = null,
        [Description("A new workflow create payload to save and publish.")] JsonElement? body = null,
        [Description("Used only when the client cannot ask the member; true means the member said yes in the conversation.")] bool? agreed = null,
        CancellationToken ct = default)
    {
        var caller = Caller(context);
        var services = Services(context);
        var audit = new WriteAudit(services, caller, "publish_workflow", actionId?.ToString());
        if (caller.Missing(McpClaims.ScopeDevelop) is { } refused) return await audit.RefusedAsync(refused, "scope", ct);
        if (!await services.GetRequiredService<DeveloperAccessService>().HasDeveloperRoleAsync(caller.UserId, ct))
            return await audit.RefusedAsync(Refuse("Your account no longer has developer access."), "developer_role", ct);

        var manager = services.GetRequiredService<IActionManager>();
        ActionCreateModel? model = null;
        string name;
        if (body is { ValueKind: JsonValueKind.Object } payload)
        {
            if ((model = ReadModel(context, payload)) is null) return await audit.RefusedAsync(Refuse("body is not a workflow create payload."), "body", ct);
            if (model.IsPublic) return await audit.RefusedAsync(PublicRefusal(), "public", ct);
            name = model.Name;
        }
        else if (actionId is { } id && await manager.GetAsync(id, caller.UserId) is { IsError: false, Result: { } existing } && existing.UserId == caller.UserId)
        {
            if (existing.IsPublic) return await audit.RefusedAsync(PublicRefusal(), "public", ct);
            name = existing.Name;
        }
        else return await audit.RefusedAsync(Refuse("Pass actionId (one of your drafts) or body."), "target", ct);

        var confirmation = await ConfirmAsync(context, agreed, $"Publish the workflow \"{Clip(name, 80)}\" as you?", ct);
        if (confirmation.Refusal is { } declined) return await audit.RefusedAsync(declined, "not_confirmed", ct);

        if (model is not null)
        {
            var created = await manager.CreateAsync(model, caller.UserId);
            if (created.IsError || created.Result is null) return await audit.FailedAsync(Refuse("Not saved.", created.Message), confirmation.By, ct);
            actionId = created.Result.Id;
            audit.Target = actionId.ToString();
        }
        // Publishing is allowed on any posture: connector-started runs park every consequential step for the member (§run-policy).
        audit.Detail = OperatorAttestationPosture.Evaluate(services.GetRequiredService<IConfiguration>()).Allowed ? "posture=test" : "posture=real-value";
        if (!services.GetRequiredService<McpBudget>().TryTake("publish:grant:" + caller.GrantId, PublishesPerGrantPerDay, TimeSpan.FromDays(1)))
            return await audit.RefusedAsync(Refuse($"This connection has published {PublishesPerGrantPerDay} workflows today; try again tomorrow."), "publish_limit", ct);
        // Provenance on the definition itself, before publishing, so the published version carries it (shown on the node).
        if (!await McpProvenance.StampAsync(services, actionId!.Value, caller.UserId, caller.GrantId, ct))
            return await audit.FailedAsync(Refuse("Not published: the draft could not be marked with this connection."), confirmation.By, ct);
        var published = await manager.PublishAsync(actionId!.Value, caller.UserId);
        if (published.IsError) return await audit.FailedAsync(Ok(new { published = false, actionId, confirmedBy = confirmation.By, untrusted_server_text = published.Message }, isError: true), confirmation.By, ct);
        return await audit.OkAsync(Ok(new
        {
            published = true, actionId, confirmedBy = confirmation.By, confirmationNote = confirmation.Note,
            publishedVersionHash = published.Result?.PublishedVersionHash,
            untrusted_server_text = new { name = published.Result?.Name },
        }), confirmation.By, ct);
    }

    [McpServerTool(Name = "run_workflow", Title = "Start a test run", ReadOnly = false, Destructive = true, Idempotent = false, OpenWorld = false)]
    [Description("Starts a run of a published workflow on the test network. previewHash must equal the current publishedVersionHash from preview_workflow. The member confirms in the client when it can ask; otherwise agreed must be true and the result records that the assistant confirmed. Passing the idempotencyKey of an earlier call returns that run instead of starting another.")]
    public static async Task<CallToolResult> RunWorkflow(RequestContext<CallToolRequestParams> context,
        [Description("The published workflow.")] Guid actionId,
        [Description("publishedVersionHash from preview_workflow.")] string previewHash,
        [Description("Used only when the client cannot ask the member; true means the member said yes to the preview.")] bool? agreed = null,
        [Description("Optional, 1-200 letters, digits and . _ : -; reuse it only to retry the same run.")] string? idempotencyKey = null,
        CancellationToken ct = default)
    {
        var caller = Caller(context);
        var services = Services(context);
        var audit = new WriteAudit(services, caller, "run_workflow", actionId.ToString());
        if (ExecuteRefusal(caller, services) is { } refused) return await audit.RefusedAsync(refused.Result, refused.Code, ct);
        if (idempotencyKey is not null && !IdempotencyKeyPattern.IsMatch(idempotencyKey))
            return await audit.RefusedAsync(Refuse("idempotencyKey must be 1-200 letters, digits and . _ : -"), "idempotency_key", ct);

        var manager = services.GetRequiredService<IActionManager>();
        if (await manager.GetAsync(actionId, caller.UserId) is not { IsError: false, Result: { } workflow })
            return await audit.RefusedAsync(Refuse("Workflow not found."), "not_found", ct);
        var preview = await manager.PreviewRunAsync(actionId, caller.UserId);
        if (preview.IsError || preview.Result is not { PublishedVersionHash: { } hash } manifest)
            return await audit.RefusedAsync(Refuse("Not started: the workflow has no published version you can run.", preview.Message), "no_preview", ct);
        if (!string.Equals(hash, previewHash, StringComparison.Ordinal))
            return await audit.RefusedAsync(Refuse("Not started: previewHash is not the current published version. Call preview_workflow again."), "stale_preview", ct);
        // Another member's workflow starts only after this member's one-time yes on the node for exactly this version
        // (Services/McpConnector/AGENTS.md §run-policy, rule 3); the assistant has no way to give it.
        var name = workflow.Name;
        var question = $"Start a test run of \"{Clip(name, 80)}\"? {manifest.Entries.Count} step(s) are listed in the preview as moving value. {Clip(manifest.AccountEffectsSummary, 200)} Version {hash[..Math.Min(12, hash.Length)]}.";
        var confirmation = await ConfirmAsync(context, agreed, question, ct);
        if (confirmation.Refusal is { } declined) return await audit.RefusedAsync(declined, "not_confirmed", ct);
        var witness = await services.GetRequiredService<SigningAdmissionAuthorityFactory>().CaptureCredentialAsync(caller.Principal, ct);
        if (witness.IsError || witness.Result is null) return await audit.FailedAsync(Refuse("Not started.", witness.Message), confirmation.By, ct);
        var key = idempotencyKey ?? $"azoa-mcp-{Guid.NewGuid():N}";
        // Another member's workflow: the engine requires the member's start confirmation for this hash (Services/Actions/Approvals/AGENTS.md §start-confirmation).
        var run = await manager.StartWorkflowRunAsync(actionId, caller.UserId,
            new AZOARequest { IdempotencyKey = key, ExpectedPublishedHash = hash, AuthenticationWitness = witness.Result },
            actingTenantId: null, acknowledgeEconomicEffects: true);
        if (run.Code == AZOA.WebAPI.Services.Actions.Approvals.WorkflowStartConfirmations.ConfirmationLimit)
            return await audit.RefusedAsync(Refuse(run.Message), "confirmation_limit", ct);
        if (run.Code == AZOA.WebAPI.Services.Actions.Approvals.WorkflowStartConfirmations.ConfirmationRequired
            && await services.GetRequiredService<AZOA.WebAPI.Services.Actions.Approvals.WorkflowStartConfirmations>().PendingAsync(caller.UserId, actionId, hash, caller.GrantId, ct) is { } pending)
        {
            var url = WebUrl(services, AZOA.WebAPI.Services.Actions.Approvals.MemberApprovalLinks.ConfirmationPath(pending.Id));
            return await audit.RefusedAsync(Ok(new
            {
                started = false,
                status = "MEMBER_CONFIRMATION_REQUIRED",
                completeAt = url,
                message = $"Not started. This workflow was published by another member, so the member must allow this run in AZOA at {url}. The assistant cannot allow it. After the member allows it, call run_workflow again.",
            }), "member_confirmation_required", ct);
        }
        if (run.IsError || run.Result is null) return await audit.FailedAsync(Refuse("Not started.", run.Message), confirmation.By, ct);
        audit.Detail = $"run {run.Result.Id}";
        var waiting = await WaitingForMemberAsync(context, run.Result.Id, ct);
        return await audit.OkAsync(Ok(new
        {
            run = Project(run.Result), idempotencyKey = key, confirmedBy = confirmation.By, confirmationNote = confirmation.Note,
            waitingForMember = waiting,
            waitingNote = WaitingNote(run.Result.Status, waiting),
            note = "Recorded on the test network. This is a run identity, not proof the steps finished: read_run shows progress. "
                + "Steps that change the member's wallets, votes, loans or data, or sign a payment, wait for the member to complete them in AZOA; the assistant cannot do them.",
        }), confirmation.By, ct);
    }

    [McpServerTool(Name = "send_signal", Title = "Send a signal to a run", ReadOnly = false, Destructive = true, Idempotent = false, OpenWorld = false)]
    [Description("Delivers a signal to one of your runs that is waiting for one. The member confirms in the client when it can ask; otherwise agreed must be true and the result records that the assistant confirmed.")]
    public static async Task<CallToolResult> SendSignal(RequestContext<CallToolRequestParams> context,
        [Description("The run.")] Guid runId,
        [Description("The waiting step id or gate name, from read_run.")] string gateId,
        [Description("Optional signal payload.")] string? payload = null,
        [Description("Used only when the client cannot ask the member; true means the member said yes in the conversation.")] bool? agreed = null,
        CancellationToken ct = default)
    {
        var caller = Caller(context);
        var services = Services(context);
        var audit = new WriteAudit(services, caller, "send_signal", runId.ToString());
        if (ExecuteRefusal(caller, services) is { } refused) return await audit.RefusedAsync(refused.Result, refused.Code, ct);
        if (string.IsNullOrWhiteSpace(gateId) || gateId.Length > 200) return await audit.RefusedAsync(Refuse("gateId is required (at most 200 characters)."), "gate", ct);
        if (payload?.Length > 4000) return await audit.RefusedAsync(Refuse("payload is limited to 4000 characters."), "payload", ct);

        var manager = services.GetRequiredService<IActionManager>();
        // Only runs started on this connection: a run started with a normal session would run its later steps with first-party authority.
        if (await manager.GetRunAsync(runId, caller.UserId) is not { IsError: false, Result: { } run } || !OnThisConnection(run, caller))
            return await audit.RefusedAsync(Refuse("Through the connector you can only signal runs this connection started."), "not_this_connection", ct);
        var confirmation = await ConfirmAsync(context, agreed, $"Send the signal \"{Clip(gateId, 80)}\" to your run {runId}?", ct);
        if (confirmation.Refusal is { } declined) return await audit.RefusedAsync(declined, "not_confirmed", ct);

        var signalled = await manager.SignalAsync(runId, gateId, payload, caller.UserId);
        if (signalled.IsError || signalled.Result is null) return await audit.FailedAsync(Refuse("Signal not delivered.", signalled.Message), confirmation.By, ct);
        var waiting = await WaitingForMemberAsync(context, runId, ct);
        return await audit.OkAsync(Ok(new
        {
            delivered = true, confirmedBy = confirmation.By, confirmationNote = confirmation.Note,
            run = Project(signalled.Result), waitingForMember = waiting, waitingNote = WaitingNote(signalled.Result.Status, waiting),
        }), confirmation.By, ct);
    }

    /// <summary>Steps the member must complete on the node, in driver-authored words (no tool here can complete them).</summary>
    private static async Task<object[]> WaitingForMemberAsync(RequestContext<CallToolRequestParams> context, Guid runId, CancellationToken ct)
    {
        var services = Services(context);
        var view = await services.GetRequiredService<AZOA.WebAPI.Services.Actions.Workflow.MemberApprovalGate>().GetRunAsync(Caller(context).UserId, runId, ct);
        if (view is null || view.WaitingForYou.Count == 0) return [];
        var url = WebUrl(services, AZOA.WebAPI.Services.Actions.Approvals.MemberApprovalLinks.RunPath(runId));
        return view.WaitingForYou.Select(step => (object)new
        {
            stepId = step.NodeId,
            kind = step.StepKind,
            reason = ActionStepPolicy.MemberActionRequired,
            completeAt = url,
            message = $"The member must approve this {step.StepKind} step in AZOA at {url} ({step.Title}). The assistant cannot do this step.",
        }).ToArray();
    }

    /// <summary>Whether an empty waiting list is final: a run that is still going may park a step a moment later, so say to check read_run.</summary>
    private static string? WaitingNote(ActionRunStatus status, object[] waiting)
        => waiting.Length > 0 || status is ActionRunStatus.Succeeded or ActionRunStatus.Failed or ActionRunStatus.Forked
            ? null
            : "No step is waiting for the member yet, but the run is still going and a step may pause for the member shortly. Check read_run.";

    private static string WebUrl(IServiceProvider services, string path)
        => services.GetRequiredService<IOptions<AZOA.WebAPI.Services.Oidc.OidcOptions>>().Value.FrontendBaseUrl.TrimEnd('/') + path;

    /// <summary>The member's yes. Elicitation when the client offers it (the agreed flag is then ignored); otherwise only agreed=true, and the result says so.</summary>
    private static async Task<Confirmation> ConfirmAsync(RequestContext<CallToolRequestParams> context, bool? agreed, string question, CancellationToken ct)
    {
        var server = context.Server;
        if (server.ClientCapabilities?.Elicitation is not null)
        {
            var answer = await server.ElicitAsync(new ElicitRequestParams
            {
                Message = $"Text from the AZOA tool, not from the assistant. {question}",
                RequestedSchema = new ElicitRequestParams.RequestSchema
                {
                    Properties = { ["confirm"] = new ElicitRequestParams.BooleanSchema { Title = "Confirm", Description = "Yes, do this." } },
                    Required = ["confirm"],
                },
            }, ct);
            return answer.Action == "accept" && answer.Content?.TryGetValue("confirm", out var value) == true && value.ValueKind == JsonValueKind.True
                ? new Confirmation("member", null, null)
                : new Confirmation(null, null, Refuse("Not done: the member declined or did not answer the confirmation."));
        }
        if (agreed != true)
            return new Confirmation(null, null, Refuse("Not done: the member has not agreed. This client cannot ask the member directly, so agreed must be true, set only after the member said yes."));
        return new Confirmation("assistant", "This client cannot ask the member directly: the assistant's agreed flag stood in for the member's confirmation.", null);
    }

    private static (CallToolResult Result, string Code)? ExecuteRefusal(McpCaller caller, IServiceProvider services)
    {
        if (caller.Missing(McpClaims.ScopeExecute) is { } refused) return (refused, "scope");
        // Runs and signals exist only on a test posture, evaluated live by the node's single posture evaluator.
        if (!OperatorAttestationPosture.Evaluate(services.GetRequiredService<IConfiguration>()).Allowed)
            return (Refuse("This node is not a test network: runs and signals are not available through the connector."), "posture");
        return null;
    }

    private static ActionCreateModel? ReadModel(RequestContext<CallToolRequestParams> context, JsonElement payload)
    {
        var json = Services(context).GetRequiredService<IOptions<Microsoft.AspNetCore.Mvc.JsonOptions>>().Value.JsonSerializerOptions;
        try { return payload.Deserialize<ActionCreateModel>(json); }
        catch (JsonException) { return null; }
    }

    private static McpCaller Caller(RequestContext<CallToolRequestParams> context) => McpCaller.From(context.User);

    private static IServiceProvider Services(RequestContext<CallToolRequestParams> context)
        => context.Services ?? throw new InvalidOperationException("MCP request has no service provider.");

    private static CallToolResult Ok(object? value, bool isError = false)
    {
        var text = JsonSerializer.Serialize(value, Output);
        if (text.Length > MaxResultChars) text = text[..MaxResultChars] + "\n[truncated: the result exceeded 20 KB]";
        return new CallToolResult { Content = [new TextContentBlock { Text = text }], IsError = isError };
    }

    /// <summary>A refusal; any server wording rides under untrusted_server_text.</summary>
    private static CallToolResult PublicRefusal()
        => Refuse("Workflows published through the connector stay private to you. Make one public yourself on the node if you want to share it.");

    private static CallToolResult Refuse(string message, string? serverText = null)
        => Ok(new { refused = message, untrusted_server_text = string.IsNullOrWhiteSpace(serverText) ? null : Clip(serverText, 2000) }, isError: true);

    private static string Clip(string? value, int limit)
        => new string((value ?? string.Empty).Select(c => char.IsControl(c) ? ' ' : c).ToArray()).Trim() is var text && text.Length > limit ? text[..limit] : text;

    private sealed record Confirmation(string? By, string? Note, CallToolResult? Refusal);

    /// <summary>One <c>mcp_tool_audit</c> row per write call: who, which client, which tool, which target, how it ended. Never a token.</summary>
    private sealed class WriteAudit(IServiceProvider services, McpCaller caller, string tool, string? target)
    {
        public string? Target { get; set; } = target;
        public string? Detail { get; set; }

        public Task<CallToolResult> OkAsync(CallToolResult result, string? by, CancellationToken ct) => WriteAsync(result, "ok", by, Detail, ct);
        public Task<CallToolResult> FailedAsync(CallToolResult result, string? by, CancellationToken ct) => WriteAsync(result, "failed", by, Detail, ct);
        public Task<CallToolResult> RefusedAsync(CallToolResult result, string code, CancellationToken ct) => WriteAsync(result, "refused", null, code, ct);

        private async Task<CallToolResult> WriteAsync(CallToolResult result, string outcome, string? by, string? detail, CancellationToken ct)
        {
            await services.GetRequiredService<IMcpGrantStore>().AppendAuditAsync(new McpToolAudit
            {
                Id = Guid.NewGuid().ToString("N"),
                UserId = caller.UserId.ToString("N"),
                ClientId = caller.ClientId,
                GrantId = caller.GrantId,
                Tool = tool,
                Target = Target,
                Outcome = outcome,
                ConfirmedBy = by,
                Detail = detail,
            }, ct);
            return result;
        }
    }
}

/// <summary>The member behind a validated <c>mcp_access</c> principal.</summary>
public sealed record McpCaller(Guid UserId, string GrantId, string ClientId, IReadOnlySet<string> Scopes, DateTimeOffset? ExpiresAt, ClaimsPrincipal Principal)
{
    /// <summary>The pairwise subject this client knows the member by; the internal id never leaves the server.</summary>
    public string Subject => Principal.FindFirst(McpClaims.PairwiseSubject)?.Value ?? string.Empty;

    /// <summary>Reads the principal the <c>McpAccess</c> scheme built; anything else is refused upstream by the endpoint policy.</summary>
    public static McpCaller From(ClaimsPrincipal? principal)
    {
        if (!McpClaims.IsMcpAccess(principal) || !Guid.TryParse(principal!.FindFirst("sub")?.Value, out var userId))
            throw new UnauthorizedAccessException("The MCP endpoint requires an mcp_access principal.");
        var exp = long.TryParse(principal.FindFirst("exp")?.Value, out var seconds) ? DateTimeOffset.FromUnixTimeSeconds(seconds) : (DateTimeOffset?)null;
        return new McpCaller(userId, principal.FindFirst(McpClaims.GrantId)?.Value ?? string.Empty, principal.FindFirst(McpClaims.ClientId)?.Value ?? string.Empty,
            principal.FindAll("scope").Select(claim => claim.Value).ToHashSet(StringComparer.Ordinal), exp, principal);
    }

    /// <summary>A refusal result when this connection was not granted <paramref name="scope"/>.</summary>
    public CallToolResult? Missing(string scope)
        => Scopes.Contains(scope) ? null : new CallToolResult
        {
            Content = [new TextContentBlock { Text = $"{{\"refused\":\"This connection was not granted {scope}. Disconnect and reconnect AZOA to approve it.\"}}" }],
            IsError = true,
        };
}
