using System.Globalization;
using System.Net;
using System.Text.Json;
using AZOA.WebAPI.Interfaces.HostedSessions;
using AZOA.WebAPI.Models.HostedSessions;
using AZOA.WebAPI.Models.Kyc;
using AZOA.WebAPI.Models.Responses;
using AZOA.WebAPI.Persistence.SurrealDb.Models;
using AZOA.WebAPI.Services.HostedSessions;
using AZOA.WebAPI.Services.Kyc;
using AZOA.WebAPI.Settings;
using Microsoft.Extensions.Options;

namespace AZOA.WebAPI.Providers.Kyc;

/// <summary>Didit v3 hosted verification: signed webhooks trigger, the decision endpoint decides. See AGENTS.md §didit.</summary>
public sealed class DiditKycProviderService(IOptions<KycSettings> options, IHostedProviderAttemptStore attempts,
    IHostedSessionStore sessions, HostedIdentityHttp transport, IHostEnvironment? environment = null)
    : PreparedHostedKycProvider(attempts, sessions, transport), IDeletableHostedSessionProvider,
        IHostedPostCompletionStatus
{
    public const string ProviderKeyValue = "didit";

    /// <summary>Terminal refusal detail for a document whose issuing state or nationality names no single country.</summary>
    public const string UnsupportedCountryCode = "KYC_DOCUMENT_COUNTRY_UNSUPPORTED";
    public const int MaxPayloadBytes = 512 * 1024;
    public const int TimestampToleranceSeconds = 300;

    private static readonly string[] PendingStatuses = ["Not Started", "In Progress", "Resubmitted", "Awaiting User"];
    private static readonly string[] InactiveStatuses = ["Expired", "Abandoned"];
    private static readonly string[] WebhookTypes = ["status.updated", "data.updated"];

    private readonly KycSettings _root = options.Value;
    private DiditKycSettings Settings => _root.Didit;

    public override KycProvider Provider => KycProvider.DIDIT;
    public override string ProviderKey => ProviderKeyValue;
    protected override string AdapterKey => ProviderKeyValue;
    protected override string ProtocolVersion => "didit-v3";
    protected override string Origin => HostedIdentityProtocol.Origin(Settings.BaseUrl, out var origin) ? origin : string.Empty;

    /// <summary>Same Idempotency-Key and body return the first create response (Didit create-session docs).</summary>
    protected override bool PermanentIdempotency => true;

    /// <summary>The verification API origin requests are sent to.</summary>
    public string ApiOrigin => Origin;

    /// <inheritdoc/>
    public override HostedSessionCapabilities GetHostedCapabilities()
    {
        var missing = new List<string>();
        var settings = Settings;
        if (Origin.Length == 0) missing.Add(DiditKycSettings.BaseUrlName);
        if (!HostedIdentityProtocol.SafeToken(settings.ApiKey, 512) || settings.ApiKey!.Trim().Length < 16) missing.Add(DiditKycSettings.ApiKeyName);
        if (settings.WebhookSecret is not { Length: >= 32 } || settings.WebhookSecret == settings.ApiKey) missing.Add(DiditKycSettings.WebhookSecretName);
        if (settings.RetiredWebhookSecret is { } retired && (retired.Secret.Length < 32 || retired.Secret == settings.ApiKey
                || retired.Secret == settings.WebhookSecret || retired.AcceptUntil <= retired.RetiredAt
                || retired.AcceptUntil > retired.RetiredAt.AddHours(24))) missing.Add(DiditKycSettings.RetiredWebhookSecretName);
        if (!Guid.TryParse(settings.WorkflowId, out _)) missing.Add(DiditKycSettings.WorkflowIdName);
        if (settings.RedirectOrigins.Length == 0 || settings.RedirectOrigins.Any(origin => !HostedIdentityProtocol.Origin(origin, out _)))
            missing.Add(DiditKycSettings.RedirectOriginsName);
        if (!Uri.TryCreate(settings.ReturnUrl, UriKind.Absolute, out var returnUrl) || returnUrl.Scheme != Uri.UriSchemeHttps
            || !string.IsNullOrEmpty(returnUrl.UserInfo) || !string.IsNullOrEmpty(returnUrl.Fragment)
            || returnUrl.IsLoopback || IdentomatKycProviderService.IsInternalHost(returnUrl)) missing.Add(DiditKycSettings.ReturnUrlName);
        // A production host never trusts sandbox verdicts, whatever the setting says.
        if (ExpectedEnvironment is null || (ExpectedEnvironment == "sandbox" && environment?.IsProduction() == true))
            missing.Add(DiditKycSettings.ExpectedEnvironmentName);
        return new() { ProviderKey = ProviderKey, FlowKind = FlowKind, Available = missing.Count == 0,
            MissingConfigurationKeys = missing, UnavailableReason = missing.Count == 0 ? null : "Didit identity verification is not fully configured." };
    }

    /// <summary><c>live</c> or <c>sandbox</c> when configured, else null.</summary>
    public string? ExpectedEnvironment => Settings.ExpectedEnvironment?.Trim().ToLowerInvariant() is "live" or "sandbox"
        ? Settings.ExpectedEnvironment.Trim().ToLowerInvariant() : null;

    /// <summary>True when a payload's <c>environment</c> is exactly the node's expected one.</summary>
    public bool EnvironmentMatches(JsonElement root)
        => ExpectedEnvironment is { } expected && HostedIdentityProtocol.Text(root, "environment") == expected;

    protected override string RequestBody(HostedSessionRequest request) => JsonSerializer.Serialize(new Dictionary<string, string?>
    {
        ["workflow_id"] = Guid.Parse(Settings.WorkflowId!).ToString("D"),
        ["vendor_data"] = request.SessionId!.Value.ToString("N"),
        ["callback"] = Settings.ReturnUrl,
    });

    protected override async Task<AZOAResult<HostedSessionCreation>> SendCreationAsync(HostedProviderAttempt attempt, bool recovery, CancellationToken ct)
    {
        try
        {
            using (var original = HostedIdentityProtocol.Parse(attempt.RequestJson))
                if (HostedIdentityProtocol.Text(original.RootElement, "vendor_data") != attempt.Id) return Invalid<HostedSessionCreation>();
            var response = await SendAsync(HttpMethod.Post, "/v3/session/", attempt.RequestJson, attempt.Id, ct);
            if (response.IsError || response.Result is null) return AZOAResult<HostedSessionCreation>.Failure(response.Message);
            if (response.Result.Status is not (HttpStatusCode.Created or HttpStatusCode.OK)) return Invalid<HostedSessionCreation>();
            using var document = HostedIdentityProtocol.Parse(response.Result.Body, MaxPayloadBytes);
            var root = document.RootElement;
            var url = HostedIdentityProtocol.Text(root, "url");
            if (!Guid.TryParse(HostedIdentityProtocol.Text(root, "session_id"), out var id)
                || HostedIdentityProtocol.Text(root, "vendor_data") != attempt.Id || !SameWorkflow(root)
                || !HostedIdentityProtocol.Redirect(url, Settings.RedirectOrigins)) return Invalid<HostedSessionCreation>();
            DateTimeOffset? expiresAt = DateTimeOffset.TryParse(HostedIdentityProtocol.Text(root, "expires_at"), CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal, out var expiry) ? expiry : null;
            return AZOAResult<HostedSessionCreation>.Success(new() { ProviderSessionId = id.ToString("D"), RedirectUrl = url!, ExpiresAt = expiresAt });
        }
        catch (JsonException) { return Invalid<HostedSessionCreation>(); }
    }

    /// <inheritdoc/>
    public override AZOAResult<HostedCallbackTrigger> VerifyCallback(string rawBody, IReadOnlyDictionary<string, string> headers)
    {
        var now = DateTimeOffset.UtcNow;
        if (!GetHostedCapabilities().Available || !headers.TryGetValue("X-Timestamp", out var stamp)
            || !long.TryParse(stamp, NumberStyles.None, CultureInfo.InvariantCulture, out var headerSeconds)
            || !Fresh(headerSeconds, now) || !SignatureMatches(rawBody, headers, now)) return Invalid<HostedCallbackTrigger>();
        try
        {
            using var document = HostedIdentityProtocol.Parse(rawBody, MaxPayloadBytes);
            var root = document.RootElement;
            var eventId = HostedIdentityProtocol.Text(root, "event_id");
            // The body timestamp is covered by the signature; the header alone is not.
            if (!root.TryGetProperty("timestamp", out var signedStamp) || !signedStamp.TryGetInt64(out var bodySeconds) || !Fresh(bodySeconds, now)
                || !WebhookTypes.Contains(HostedIdentityProtocol.Text(root, "webhook_type")) || !EnvironmentMatches(root)
                || !HostedIdentityProtocol.SafeToken(eventId, 128)
                || !Guid.TryParse(HostedIdentityProtocol.Text(root, "session_id"), out var session)) return Invalid<HostedCallbackTrigger>();
            Guid? attempt = Guid.TryParseExact(HostedIdentityProtocol.Text(root, "vendor_data"), "N", out var parsed) ? parsed : null;
            return AZOAResult<HostedCallbackTrigger>.Success(new() { ProviderSessionId = session.ToString("D"), AttemptId = attempt,
                EventId = eventId, EventType = HostedIdentityProtocol.Text(root, "webhook_type") });
        }
        catch (JsonException) { return Invalid<HostedCallbackTrigger>(); }
    }

    /// <inheritdoc/>
    public override async Task<AZOAResult<HostedSessionOutcome>> FetchAuthoritativeOutcomeAsync(string providerSessionId, CancellationToken ct = default)
    {
        if (!GetHostedCapabilities().Available || !Guid.TryParse(providerSessionId, out var sessionId)) return Invalid<HostedSessionOutcome>();
        var canonical = sessionId.ToString("D");
        var attempt = await Attempts.GetByRemoteAsync(AdapterKey, Origin, canonical, ct);
        if (attempt is null) return Invalid<HostedSessionOutcome>();
        var response = await SendAsync(HttpMethod.Get, $"/v3/session/{canonical}/decision/", null, null, ct);
        if (response.IsError || response.Result is null || response.Result.Status != HttpStatusCode.OK) return Invalid<HostedSessionOutcome>();
        try
        {
            using var document = HostedIdentityProtocol.Parse(response.Result.Body, MaxPayloadBytes);
            var root = document.RootElement;
            if (!Guid.TryParse(HostedIdentityProtocol.Text(root, "session_id"), out var echoed) || echoed != sessionId
                || HostedIdentityProtocol.Text(root, "vendor_data") != attempt.Id || !EnvironmentMatches(root) || !SameWorkflow(root))
                return Invalid<HostedSessionOutcome>();
            var status = HostedIdentityProtocol.Text(root, "status");
            if (PendingStatuses.Contains(status)) return AZOAResult<HostedSessionOutcome>.Success(new() { SessionExists = true, Outcome = "PENDING" });
            // In Review is a human decision still owed: non-terminal, like Identomat MANUAL_CHECK.
            if (status == "In Review")
                return AZOAResult<HostedSessionOutcome>.Success(new() { SessionExists = true, Outcome = "IN_REVIEW", IsManualReview = true });
            if (status is not ("Approved" or "Declined" or "Kyc Expired") && !InactiveStatuses.Contains(status)) return Invalid<HostedSessionOutcome>();

            HostedSessionSubjectAttributes? subject = null;
            DateTimeOffset? validUntil = null;
            HostedSessionAmlEvidence? aml = null;
            string? detail = null;
            if (status == "Approved")
            {
                var read = TryReadSubject(root, out subject, out validUntil);
                if (read == SubjectRead.Invalid) return Invalid<HostedSessionOutcome>();
                // A country no person key can name is a terminal refusal, never an endless retry.
                if (read == SubjectRead.UnsupportedCountry) { status = "Country Unsupported"; detail = UnsupportedCountryCode; subject = null; validUntil = null; }
            }
            if (status == "Approved")
            {
                aml = new() { Source = ProviderKeyValue, ProviderReference = canonical,
                    ScreeningsJson = root.TryGetProperty("aml_screenings", out var screenings) && screenings.ValueKind == JsonValueKind.Array
                        ? screenings.GetRawText() : null };
            }
            // AML is screening evidence, read fresh on every resume; only the identity verdict is pinned.
            var decisionId = "didit:" + canonical + ":" + status;
            var digest = HostedIdentityProtocol.Digest(JsonSerializer.Serialize(new { sessionId = canonical, attempt.Id, attempt.SubjectId,
                status, subject, validUntil }));
            if (!await Attempts.PinTerminalAsync(attempt.Id, canonical, decisionId, digest, ct)) return Invalid<HostedSessionOutcome>();
            return AZOAResult<HostedSessionOutcome>.Success(new() { SessionExists = true, IsTerminal = true, IsApproved = status == "Approved",
                Outcome = status!.ToUpperInvariant().Replace(' ', '_'), Detail = detail, Subject = subject, EvidenceValidUntil = validUntil, AmlEvidence = aml });
        }
        catch (JsonException) { return Invalid<HostedSessionOutcome>(); }
    }

    /// <summary>
    /// One authoritative read of a completed session: what its status means for the approval (cause-aware,
    /// deny-by-default) and the AML reports of the same document. See Services/Kyc/AGENTS.md §post-completion.
    /// </summary>
    public async Task<AZOAResult<HostedPostCompletionRead>> ReadPostCompletionAsync(string providerSessionId, CancellationToken ct = default)
    {
        if (!GetHostedCapabilities().Available || !Guid.TryParse(providerSessionId, out var sessionId)) return Invalid<HostedPostCompletionRead>();
        var canonical = sessionId.ToString("D");
        var attempt = await Attempts.GetByRemoteAsync(AdapterKey, Origin, canonical, ct);
        if (attempt is null) return Invalid<HostedPostCompletionRead>();
        var response = await SendAsync(HttpMethod.Get, $"/v3/session/{canonical}/decision/", null, null, ct);
        if (response.IsError || response.Result is null || response.Result.Status != HttpStatusCode.OK) return Invalid<HostedPostCompletionRead>();
        try
        {
            using var document = HostedIdentityProtocol.Parse(response.Result.Body, MaxPayloadBytes);
            var root = document.RootElement;
            if (!Guid.TryParse(HostedIdentityProtocol.Text(root, "session_id"), out var echoed) || echoed != sessionId
                || HostedIdentityProtocol.Text(root, "vendor_data") != attempt.Id || !EnvironmentMatches(root) || !SameWorkflow(root))
                return Invalid<HostedPostCompletionRead>();
            var hasAml = root.TryGetProperty("aml_screenings", out var screenings) && screenings.ValueKind == JsonValueKind.Array;
            var aml = new HostedSessionAmlEvidence { Source = ProviderKeyValue, ProviderReference = canonical,
                ScreeningsJson = hasAml ? screenings.GetRawText() : null };
            var status = HostedIdentityProtocol.Text(root, "status");
            var identityApproved = IdentityChecksApproved(root);
            var amlAdverse = hasAml && screenings.EnumerateArray()
                .Any(entry => HostedIdentityProtocol.Text(entry, "status") is "Declined" or "In Review");
            HostedSessionSubjectAttributes? subject = null;
            DateTimeOffset? validUntil = null;
            // A restore names WHO was re-approved; an unreadable subject keeps the approval suspended.
            var subjectRead = status == "Approved" && identityApproved ? TryReadSubject(root, out subject, out validUntil) : SubjectRead.Invalid;
            var amlOnly = identityApproved && OtherFeaturesApproved(root) && amlAdverse;
            var (action, reason) = status switch
            {
                "Approved" when identityApproved && subjectRead == SubjectRead.Ok => (KycPostCompletionAction.Restore, "provider-re-approved"),
                "Approved" when identityApproved => (KycPostCompletionAction.Suspend, "provider-subject-unreadable"),
                "Approved" => (KycPostCompletionAction.Suspend, "provider-identity-checks-not-approved"),
                // AML-caused decline: the identity still stands; the AML stream shuts the gate and an operator can review it.
                // AML-only only when the decision positively shows every other check passed; recovery still demands proof
                // that the AML stream took the evidence before it accepts "None".
                "Declined" when amlOnly => (KycPostCompletionAction.None, "provider-declined-aml"),
                // Identity cause, or a cause the document cannot show: fail closed.
                "Declined" => (KycPostCompletionAction.Revoke, "provider-declined-after-approval"),
                "Kyc Expired" => (KycPostCompletionAction.Expire, "provider-kyc-expired"),
                _ => (KycPostCompletionAction.Suspend, "provider-status:" + (HostedIdentityProtocol.SafeToken(status, 40) ? status : "unknown")),
            };
            return AZOAResult<HostedPostCompletionRead>.Success(new(action, reason, aml,
                action == KycPostCompletionAction.Restore ? subject : null, action == KycPostCompletionAction.Restore ? validUntil : null));
        }
        catch (JsonException) { return Invalid<HostedPostCompletionRead>(); }
    }

    // Keys that carry no verification verdict of their own (decision_trace mirrors the session status).
    private static readonly HashSet<string> NonFeatureKeys = new(StringComparer.Ordinal)
        { "decision_trace", "reviews", "metadata", "expected_details", "contact_details", "callback", "features", "status" };

    // Any other key carrying a status (array entries or an object) must be Approved; an unknown failing key means the
    // cause is unknown, so the decline is never classified AML-only.
    private static bool OtherFeaturesApproved(JsonElement root)
    {
        foreach (var property in root.EnumerateObject())
        {
            if (property.Name is "id_verifications" or "liveness_checks" or "face_matches" or "aml_screenings" || NonFeatureKeys.Contains(property.Name))
                continue;
            var entries = property.Value.ValueKind switch
            {
                JsonValueKind.Array => property.Value.EnumerateArray().ToList(),
                JsonValueKind.Object => [property.Value],
                _ => [],
            };
            if (entries.Any(entry => entry.ValueKind == JsonValueKind.Object && entry.TryGetProperty("status", out _)
                    && HostedIdentityProtocol.Text(entry, "status") != "Approved"))
                return false;
        }
        return true;
    }

    // The checks the original approval passed: every identity report approved, plus the required biometrics.
    private bool IdentityChecksApproved(JsonElement root)
        => AllApproved(root, "id_verifications", required: true) && AllApproved(root, "liveness_checks", required: Settings.RequireLiveness)
            && AllApproved(root, "face_matches", required: Settings.RequireFaceMatch);
    /// <inheritdoc/>
    public async Task<AZOAResult<bool>> DeleteProviderSessionAsync(string providerSessionId, CancellationToken ct = default)
    {
        if (!GetHostedCapabilities().Available || !Guid.TryParse(providerSessionId, out var sessionId))
            return AZOAResult<bool>.Failure("The Didit session cannot be deleted from this configuration.");
        var response = await SendAsync(HttpMethod.Delete, $"/v3/session/{sessionId:D}/delete/", null, null, ct);
        return response.IsError || response.Result is null ? AZOAResult<bool>.Failure(response.Message)
            : response.Result.Status is HttpStatusCode.OK or HttpStatusCode.NotFound ? AZOAResult<bool>.Success(true)
            : AZOAResult<bool>.Failure("The Didit session deletion was refused.");
    }

    /// <summary>One authenticated call to the Didit verification API.</summary>
    public async Task<AZOAResult<HostedIdentityHttp.Response>> SendAsync(HttpMethod method, string path, string? jsonBody,
        string? idempotencyKey, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(method, Origin + path);
        request.Headers.Add("x-api-key", Settings.ApiKey!.Trim());
        if (idempotencyKey is not null) request.Headers.Add("Idempotency-Key", idempotencyKey);
        if (jsonBody is not null) request.Content = new StringContent(jsonBody, System.Text.Encoding.UTF8, "application/json");
        return await Transport.SendAsync(request, ct, MaxPayloadBytes);
    }

    private bool SameWorkflow(JsonElement root)
        => Guid.TryParse(HostedIdentityProtocol.Text(root, "workflow_id"), out var workflow)
            && Guid.TryParse(Settings.WorkflowId, out var configured) && workflow == configured;

    private static bool Fresh(long seconds, DateTimeOffset now)
        => Math.Abs((decimal)now.ToUnixTimeSeconds() - seconds) <= TimestampToleranceSeconds;

    // X-Signature is HMAC-SHA256 over the exact raw body; -Previous carries the replaced secret's signature for 24h.
    private bool SignatureMatches(string rawBody, IReadOnlyDictionary<string, string> headers, DateTimeOffset now)
    {
        var secrets = new List<string> { Settings.WebhookSecret! };
        if (Settings.RetiredWebhookSecret is { } retired && retired.RetiredAt <= now && retired.AcceptUntil >= now) secrets.Add(retired.Secret);
        var matched = false;
        foreach (var header in new[] { "X-Signature", "X-Signature-Previous" })
            if (headers.TryGetValue(header, out var signature))
                foreach (var secret in secrets)
                    matched |= HostedIdentityProtocol.VerifyHmac(signature.Trim().ToLowerInvariant(), secret, rawBody);
        return matched;
    }

    private enum SubjectRead { Ok, Invalid, UnsupportedCountry }

    private SubjectRead TryReadSubject(JsonElement root, out HostedSessionSubjectAttributes? subject, out DateTimeOffset? validUntil)
    {
        subject = null;
        validUntil = null;
        // Liveness and face match are required unless the operator explicitly configured a document-only workflow.
        if (!AllApproved(root, "id_verifications", required: true) || !AllApproved(root, "liveness_checks", required: Settings.RequireLiveness)
            || !AllApproved(root, "face_matches", required: Settings.RequireFaceMatch)) return SubjectRead.Invalid;
        var identity = root.GetProperty("id_verifications")[0];
        var first = HostedIdentityProtocol.Text(identity, "first_name");
        var last = HostedIdentityProtocol.Text(identity, "last_name");
        var birth = HostedIdentityProtocol.Text(identity, "date_of_birth");
        var number = HostedIdentityProtocol.Text(identity, "document_number");
        var issuingCode = HostedIdentityProtocol.Text(identity, "issuing_state");
        var nationalityCode = HostedIdentityProtocol.Text(identity, "nationality");
        if (!HostedIdentityProtocol.SafeToken(first, 200) || !HostedIdentityProtocol.SafeToken(last, 200)
            || !DateOnly.TryParseExact(birth, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var birthday)
            || birthday > DateOnly.FromDateTime(DateTime.UtcNow) || !HostedIdentityProtocol.SafeToken(issuingCode, 8)
            || !HostedIdentityProtocol.SafeToken(nationalityCode, 8) || !HostedIdentityProtocol.SafeToken(number, 128)) return SubjectRead.Invalid;
        var issuing = IsoCountryCodes.ToAlpha2(issuingCode);
        var citizenship = IsoCountryCodes.ToAlpha2(nationalityCode);
        if (issuing is null || citizenship is null) return SubjectRead.UnsupportedCountry;
        var expiration = HostedIdentityProtocol.Text(identity, "expiration_date");
        if (expiration is not null)
        {
            if (!DateOnly.TryParseExact(expiration, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var expiry)) return SubjectRead.Invalid;
            validUntil = new DateTimeOffset(expiry.ToDateTime(TimeOnly.MaxValue, DateTimeKind.Utc));
        }
        subject = new() { FirstName = first!.Trim(), LastName = last!.Trim(), Birthday = birth, IssuingState = issuing,
            DocumentNumber = number!.Trim(), Citizenship = citizenship };
        return SubjectRead.Ok;
    }

    private static bool AllApproved(JsonElement root, string feature, bool required)
    {
        if (!root.TryGetProperty(feature, out var entries) || entries.ValueKind == JsonValueKind.Null) return !required;
        return entries.ValueKind == JsonValueKind.Array && entries.GetArrayLength() > 0
            && entries.EnumerateArray().All(entry => HostedIdentityProtocol.Text(entry, "status") == "Approved");
    }
}
