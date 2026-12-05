// SPDX-License-Identifier: UNLICENSED
// Hand-authored SurrealDB POCOs for the OIDC provider; see Services/Oidc/AGENTS.md.

#nullable enable

using SurrealForge.Client;
using SurrealForge.Client.Schema;

namespace AZOA.WebAPI.Models.Oidc
{
    [SurrealTable("oidc_client", Aggregate = "OidcClient (registered relying party)", Guardrail = "G6 SCHEMAFULL")]
    [SurrealNote("Registered by an operator. Redirect URIs match exactly (ordinal). Secret is an OpaqueTokenDigest, never plaintext. Retired clients are refused everywhere.")]
    [Slice("identity")]
    [Index("oidc_client_tenant", Fields = new[] { "tenant_id" })]
    [Index("oidc_client_status", Fields = new[] { "status" })]
    public partial class OidcClient : ISurrealRecord
    {
        public const string SchemaNameConst = "oidc_client";
        public string SchemaName => SchemaNameConst;

        /// <summary>The OAuth client_id.</summary>
        [Id]
        [Required(NotEmpty = true)]
        public string Id { get; set; } = string.Empty;

        [Required(NotEmpty = true)]
        public string DisplayName { get; set; } = string.Empty;

        /// <summary>Operator-verified domain shown on the login page.</summary>
        [Required(NotEmpty = true)]
        public string VerifiedDomain { get; set; } = string.Empty;

        /// <summary>Owning tenant user id (Guid N); NONE for a client with no tenant membership.</summary>
        public string? TenantId { get; set; }

        public bool FirstParty { get; set; }

        /// <summary>Operator opt-in: a pending authorize request with <c>prompt=create</c> for this client may create an account.</summary>
        public bool AllowSignup { get; set; }

        /// <summary>Operator opt-in: this registered client may also use the MCP connector (Services/McpConnector/AGENTS.md §authorize).</summary>
        public bool McpConnector { get; set; }

        [Inside("none", "client_secret_basic")]
        public string TokenEndpointAuthMethod { get; set; } = "none";

        public string? SecretDigest { get; set; }

        public IReadOnlyList<string> RedirectUris { get; set; } = Array.Empty<string>();

        public IReadOnlyList<string> PostLogoutRedirectUris { get; set; } = Array.Empty<string>();

        /// <summary>https endpoint receiving step-up decision webhooks.</summary>
        public string? StepUpWebhookUrl { get; set; }

        [Inside("active", "retired")]
        public string Status { get; set; } = "active";

        public DateTimeOffset? DnsVerifiedAt { get; set; }

        public DateTimeOffset CreatedAt { get; set; }

        public DateTimeOffset? RetiredAt { get; set; }
    }

    [SurrealTable("oidc_pending_request", Aggregate = "OidcPendingRequest (parked authorize or end-session request)", Guardrail = "G6 SCHEMAFULL")]
    [SurrealNote("The frontend only ever sees the opaque id. Deleted on completion (single use).")]
    [Slice("identity")]
    [Index("oidc_pending_request_expiry", Fields = new[] { "expires_at" })]
    public partial class OidcPendingRequest : ISurrealRecord
    {
        public const string SchemaNameConst = "oidc_pending_request";
        public string SchemaName => SchemaNameConst;

        [Id]
        [Required(NotEmpty = true)]
        public string Id { get; set; } = string.Empty;

        [Inside("authorize", "end_session")]
        public string Kind { get; set; } = "authorize";

        [Required(NotEmpty = true)]
        public string ClientId { get; set; } = string.Empty;

        public string? RedirectUri { get; set; }
        public string? State { get; set; }
        public string? Scope { get; set; }
        public string? Nonce { get; set; }
        public string? CodeChallenge { get; set; }

        /// <summary>Space-delimited prompt tokens.</summary>
        public string? Prompt { get; set; }

        /// <summary>CAS flag: the one account this request may create has been created.</summary>
        public bool SignupClaimed { get; set; }

        /// <summary>RFC 8707 resource of an MCP connector request (the configured MCP URL); null for a relying-party sign-in.</summary>
        public string? Resource { get; set; }

        /// <summary>Client name and host shown on the consent page; for a metadata-document client they come from its document.</summary>
        public string? ClientName { get; set; }
        public string? ClientHost { get; set; }

        public DateTimeOffset CreatedAt { get; set; }
        public DateTimeOffset ExpiresAt { get; set; }
    }

    [SurrealTable("oidc_authorization_code", Aggregate = "OidcAuthorizationCode (single-use code)", Guardrail = "G6 SCHEMAFULL")]
    [SurrealNote("Record id is the lowercase hex SHA-256 of the code; the code itself is never stored. consumed_at is the single-use CAS; access_jti/revoked_at implement replay revocation and leave-site.")]
    [Slice("identity")]
    [Index("oidc_authorization_code_jti", Fields = new[] { "access_jti" })]
    [Index("oidc_authorization_code_user_client", Fields = new[] { "user_id", "client_id" })]
    public partial class OidcAuthorizationCode : ISurrealRecord
    {
        public const string SchemaNameConst = "oidc_authorization_code";
        public string SchemaName => SchemaNameConst;

        [Id]
        [Required(NotEmpty = true)]
        public string Id { get; set; } = string.Empty;

        [Required(NotEmpty = true)]
        public string ClientId { get; set; } = string.Empty;

        [Required(NotEmpty = true)]
        public string UserId { get; set; } = string.Empty;

        [Required(NotEmpty = true)]
        public string RedirectUri { get; set; } = string.Empty;

        [Required(NotEmpty = true)]
        public string CodeChallenge { get; set; } = string.Empty;

        public string Nonce { get; set; } = string.Empty;
        public string Scope { get; set; } = string.Empty;
        public long AuthTime { get; set; }
        public bool ShareAzoaId { get; set; }

        /// <summary>The MCP resource the code was issued for; null for a relying-party code. See Services/McpConnector/AGENTS.md.</summary>
        public string? Resource { get; set; }

        public DateTimeOffset CreatedAt { get; set; }
        public DateTimeOffset ExpiresAt { get; set; }
        public DateTimeOffset? ConsumedAt { get; set; }

        /// <summary>jti of the access token issued from this code.</summary>
        public string? AccessJti { get; set; }

        public DateTimeOffset? RevokedAt { get; set; }
    }

    [SurrealTable("oidc_pairwise_subject", Aggregate = "OidcPairwiseSubject (per-client subject)", Guardrail = "G6 SCHEMAFULL")]
    [SurrealNote("Reverse map (client_id, sub) -> user for step-up and leave-site. Record id = SHA-256(client|user). Rotating Oidc:PairwiseSecret is a migration (version), not a config change.")]
    [Slice("identity")]
    [Index("oidc_pairwise_subject_sub", Fields = new[] { "client_id", "sub" }, Unique = true)]
    public partial class OidcPairwiseSubject : ISurrealRecord
    {
        public const string SchemaNameConst = "oidc_pairwise_subject";
        public string SchemaName => SchemaNameConst;

        [Id]
        [Required(NotEmpty = true)]
        public string Id { get; set; } = string.Empty;

        [Required(NotEmpty = true)]
        public string ClientId { get; set; } = string.Empty;

        [Required(NotEmpty = true)]
        public string Sub { get; set; } = string.Empty;

        [Required(NotEmpty = true)]
        public string UserId { get; set; } = string.Empty;

        [Default("1")]
        public long Version { get; set; } = 1;
    }

    [SurrealTable("oidc_client_consent", Aggregate = "OidcClientConsent (user consent per client)", Guardrail = "G6 SCHEMAFULL")]
    [SurrealNote("Record id = SHA-256(user|client). share_azoa_id gates the azoa_id claim for non-first-party clients.")]
    [Slice("identity")]
    [Index("oidc_client_consent_user", Fields = new[] { "user_id" })]
    public partial class OidcClientConsent : ISurrealRecord
    {
        public const string SchemaNameConst = "oidc_client_consent";
        public string SchemaName => SchemaNameConst;

        [Id]
        [Required(NotEmpty = true)]
        public string Id { get; set; } = string.Empty;

        [Required(NotEmpty = true)]
        public string UserId { get; set; } = string.Empty;

        [Required(NotEmpty = true)]
        public string ClientId { get; set; } = string.Empty;

        public bool ShareAzoaId { get; set; }

        /// <summary>Space-separated scopes the user approved; a later request for any other scope re-asks.</summary>
        public string GrantedScopes { get; set; } = string.Empty;

        public DateTimeOffset GrantedAt { get; set; }
        public DateTimeOffset? RevokedAt { get; set; }
    }

    [SurrealTable("oidc_signing_key", Aggregate = "OidcSigningKey (ES256 key)", Guardrail = "G6 SCHEMAFULL")]
    [SurrealNote("private_key_protected is DataProtection ciphertext of the PKCS#8 key. Record id = kid. States: active -> retiring -> retired.")]
    [Slice("identity")]
    [Index("oidc_signing_key_purpose_state", Fields = new[] { "purpose", "state" })]
    public partial class OidcSigningKey : ISurrealRecord
    {
        public const string SchemaNameConst = "oidc_signing_key";
        public string SchemaName => SchemaNameConst;

        [Id]
        [Required(NotEmpty = true)]
        public string Id { get; set; } = string.Empty;

        [Inside("oidc", "webhook")]
        public string Purpose { get; set; } = "oidc";

        [Inside("active", "retiring", "retired")]
        public string State { get; set; } = "active";

        [Required(NotEmpty = true)]
        public string PrivateKeyProtected { get; set; } = string.Empty;

        [Required(NotEmpty = true)]
        public string PublicX { get; set; } = string.Empty;

        [Required(NotEmpty = true)]
        public string PublicY { get; set; } = string.Empty;

        public DateTimeOffset CreatedAt { get; set; }
        public DateTimeOffset? RetiringAt { get; set; }
        public DateTimeOffset? RetireAfter { get; set; }
    }

    [SurrealTable("oidc_email_proof", Aggregate = "OidcEmailProof (AZOA-run mailbox proof)", Guardrail = "G6 SCHEMAFULL")]
    [SurrealNote("One row per user (id = user id N). email_digest is the proven address digest; a later email change no longer matches, so the claim drops. pending_* holds the in-flight code digest.")]
    [Slice("identity")]
    public partial class OidcEmailProof : ISurrealRecord
    {
        public const string SchemaNameConst = "oidc_email_proof";
        public string SchemaName => SchemaNameConst;

        [Id]
        [Required(NotEmpty = true)]
        public string Id { get; set; } = string.Empty;

        public string? EmailDigest { get; set; }

        [Inside("azoa-mailbox")]
        public string? Method { get; set; }

        public DateTimeOffset? VerifiedAt { get; set; }
        public string? PendingEmailDigest { get; set; }
        public string? PendingCodeDigest { get; set; }
        public DateTimeOffset? PendingExpiresAt { get; set; }

        [Default("0")]
        public long PendingAttempts { get; set; }
    }

    [SurrealTable("oidc_retired_host", Aggregate = "OidcRetiredHost (never re-registrable)", Guardrail = "G6 SCHEMAFULL")]
    [SurrealNote("Retired client ids and redirect hosts are refused at registration forever. Record id = the value; unique.")]
    [Slice("identity")]
    public partial class OidcRetiredHost : ISurrealRecord
    {
        public const string SchemaNameConst = "oidc_retired_host";
        public string SchemaName => SchemaNameConst;

        [Id]
        [Required(NotEmpty = true)]
        public string Id { get; set; } = string.Empty;

        public DateTimeOffset RetiredAt { get; set; }
    }

    [SurrealTable("tenant_profile", Aggregate = "TenantProfile (public tenant card)", Guardrail = "G6 SCHEMAFULL")]
    [SurrealNote("1:1 with the tenant user; id = tenant user id N.")]
    [Slice("identity")]
    public partial class TenantProfile : ISurrealRecord
    {
        public const string SchemaNameConst = "tenant_profile";
        public string SchemaName => SchemaNameConst;

        [Id]
        [Required(NotEmpty = true)]
        public string Id { get; set; } = string.Empty;

        [Required(NotEmpty = true)]
        public string DisplayName { get; set; } = string.Empty;

        public string? VerifiedDomain { get; set; }
        public DateTimeOffset CreatedAt { get; set; }
    }

    [SurrealTable("tenant_membership", Aggregate = "TenantMembership (person joined a site)", Guardrail = "G6 SCHEMAFULL")]
    [SurrealNote("Record id = SHA-256(tenant|user); unique (tenant_id, user_id). consent_grant is not replaced by membership.")]
    [Slice("identity")]
    [Index("tenant_membership_pair", Fields = new[] { "tenant_id", "user_id" }, Unique = true)]
    [Index("tenant_membership_user", Fields = new[] { "user_id" })]
    public partial class TenantMembership : ISurrealRecord
    {
        public const string SchemaNameConst = "tenant_membership";
        public string SchemaName => SchemaNameConst;

        [Id]
        [Required(NotEmpty = true)]
        public string Id { get; set; } = string.Empty;

        [Required(NotEmpty = true)]
        public string TenantId { get; set; } = string.Empty;

        [Required(NotEmpty = true)]
        public string UserId { get; set; } = string.Empty;

        [Inside("active", "left", "ended_by_site")]
        public string Status { get; set; } = "active";

        public bool ShareAzoaId { get; set; }

        /// <summary>Explicit human roles (<c>owner</c>, <c>finance_approver</c>); none implies another and an active membership is always <c>member</c>.</summary>
        public IReadOnlyList<string> Roles { get; set; } = Array.Empty<string>();

        public DateTimeOffset JoinedAt { get; set; }
        public DateTimeOffset? EndedAt { get; set; }
    }
}
