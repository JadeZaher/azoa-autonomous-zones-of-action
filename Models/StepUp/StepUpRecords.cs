// SPDX-License-Identifier: UNLICENSED
// Hand-authored SurrealDB POCOs for the step-up approval tables. See Services/StepUp/AGENTS.md.

#nullable enable

using SurrealForge.Client;
using SurrealForge.Client.Schema;

namespace AZOA.WebAPI.Models.StepUp
{
    [SurrealTable("step_up_device",
        Aggregate = "StepUpDevice (enrolled approval device)",
        Guardrail = "G6 SCHEMAFULL")]
    [SurrealNote("Private identity table: absent from SearchableEntityType, HolonQueryRequest and the MCP allow-list. token_digest is an OpaqueTokenDigest; the raw device token is shown once. keys_json holds public keys only.")]
    [Slice("identity")]
    [Index("step_up_device_user", Fields = new[] { "user_id", "state" })]
    public partial class StepUpDevice : ISurrealRecord
    {
        public const string SchemaNameConst = "step_up_device";
        public string SchemaName => SchemaNameConst;

        /// <summary>Record id is the device id (Guid "N").</summary>
        [Id]
        [Required(NotEmpty = true)]
        public string Id { get; set; } = string.Empty;

        /// <summary>AZOA user id (Guid "N") the device approves for.</summary>
        [Required(NotEmpty = true)]
        public string UserId { get; set; } = string.Empty;

        [Required(NotEmpty = true)]
        public string Label { get; set; } = string.Empty;

        /// <summary>JSON array of <c>{alg,keyId,publicKey}</c>; publicKey is base64url.</summary>
        [Required(NotEmpty = true)]
        public string KeysJson { get; set; } = "[]";

        /// <summary>Versioned digest of the device bearer token.</summary>
        [Required(NotEmpty = true)]
        public string TokenDigest { get; set; } = string.Empty;

        [Inside("active", "removal_pending", "removed")]
        public string State { get; set; } = "active";

        /// <summary>When a pending removal takes effect; NONE unless <c>removal_pending</c>.</summary>
        public DateTimeOffset? RemovalEffectiveAt { get; set; }

        [Default("0")]
        public long StateVersion { get; set; }

        public DateTimeOffset EnrolledAt { get; set; }
    }

    [SurrealTable("step_up_enrolment_token",
        Aggregate = "StepUpEnrolmentToken (single-use device enrolment grant)",
        Guardrail = "G6 SCHEMAFULL")]
    [SurrealNote("Record id is the hex of the token digest, so redemption is a single keyed CAS on consumed_at = NONE. approval_id is set for a second device and must be approved before redemption.")]
    [Slice("identity")]
    [Index("step_up_enrolment_token_user", Fields = new[] { "user_id" })]
    public partial class StepUpEnrolmentToken : ISurrealRecord
    {
        public const string SchemaNameConst = "step_up_enrolment_token";
        public string SchemaName => SchemaNameConst;

        [Id]
        [Required(NotEmpty = true)]
        public string Id { get; set; } = string.Empty;

        [Required(NotEmpty = true)]
        public string UserId { get; set; } = string.Empty;

        public DateTimeOffset ExpiresAt { get; set; }

        public DateTimeOffset? ConsumedAt { get; set; }

        /// <summary>The <c>device.enrol</c> approval a second device waits on; NONE for the first device.</summary>
        public string? ApprovalId { get; set; }

        public DateTimeOffset CreatedAt { get; set; }
    }

    [SurrealTable("step_up_approval",
        Aggregate = "StepUpApproval (device-signed approval of one exact action)",
        Guardrail = "G6 SCHEMAFULL")]
    [SurrealNote("request_canonical is the exact signed byte string, persisted at creation; the node verifies against it, never a re-serialisation. state_version is the CAS token. Amounts are decimal strings of minor units (Persistence/SurrealDb/Models/AGENTS.md §amount-columns).")]
    [SurrealNote("subject inside request_canonical is the AZOA user id and is device-facing only; relying-party responses never carry it.")]
    [Slice("identity")]
    [Index("step_up_approval_idempotency", Fields = new[] { "idempotency_scope", "idempotency_digest" }, Unique = true)]
    [Index("step_up_approval_device", Fields = new[] { "device_id", "status" })]
    public partial class StepUpApproval : ISurrealRecord
    {
        public const string SchemaNameConst = "step_up_approval";
        public string SchemaName => SchemaNameConst;

        /// <summary>Record id is the request id (Guid "N").</summary>
        [Id]
        [Required(NotEmpty = true)]
        public string Id { get; set; } = string.Empty;

        [Required(NotEmpty = true)]
        public string UserId { get; set; } = string.Empty;

        [Required(NotEmpty = true)]
        public string DeviceId { get; set; } = string.Empty;

        [Inside("client", "azoa")]
        public string RequesterKind { get; set; } = "client";

        public string? ClientId { get; set; }

        public string? TenantId { get; set; }

        [Required(NotEmpty = true)]
        public string ActionKind { get; set; } = string.Empty;

        [Required(NotEmpty = true)]
        public string ResourceType { get; set; } = string.Empty;

        [Required(NotEmpty = true)]
        public string ResourceId { get; set; } = string.Empty;

        /// <summary>Decimal string of minor units; NONE when the action has no amount.</summary>
        public string? AmountMinor { get; set; }

        public string? Currency { get; set; }

        [Required(NotEmpty = true)]
        public string RequestCanonical { get; set; } = string.Empty;

        [Required(NotEmpty = true)]
        public string Digest { get; set; } = string.Empty;

        [Inside("pending", "approved", "rejected", "expired", "consumed")]
        public string Status { get; set; } = "pending";

        public string? SignaturesJson { get; set; }

        /// <summary>"client:{clientId}" or "azoa:{userId}"; scopes the idempotency digest.</summary>
        [Required(NotEmpty = true)]
        public string IdempotencyScope { get; set; } = string.Empty;

        [Required(NotEmpty = true)]
        public string IdempotencyDigest { get; set; } = string.Empty;

        public DateTimeOffset IssuedAt { get; set; }

        public DateTimeOffset ExpiresAt { get; set; }

        public DateTimeOffset? DecidedAt { get; set; }

        public DateTimeOffset? ConsumedAt { get; set; }

        [Default("0")]
        public long StateVersion { get; set; }
    }

    [SurrealTable("step_up_webhook_delivery",
        Aggregate = "StepUpWebhookDelivery (outbox row for the signed decision webhook)",
        Guardrail = "G6 SCHEMAFULL")]
    [SurrealNote("Outbox: inserted when an approval becomes terminal and the client has step_up_webhook_url. The pollable approval status stays the truth; a failed delivery never changes it.")]
    [Slice("identity")]
    [Index("step_up_webhook_delivery_due", Fields = new[] { "state", "next_attempt_at" })]
    [Index("step_up_webhook_delivery_approval", Fields = new[] { "approval_id" }, Unique = true)]
    public partial class StepUpWebhookDelivery : ISurrealRecord
    {
        public const string SchemaNameConst = "step_up_webhook_delivery";
        public string SchemaName => SchemaNameConst;

        [Id]
        [Required(NotEmpty = true)]
        public string Id { get; set; } = string.Empty;

        [Required(NotEmpty = true)]
        public string ApprovalId { get; set; } = string.Empty;

        [Required(NotEmpty = true)]
        public string ClientId { get; set; } = string.Empty;

        [Required(NotEmpty = true)]
        public string Url { get; set; } = string.Empty;

        /// <summary>JSON claim set signed at send time; carries no secret.</summary>
        [Required(NotEmpty = true)]
        public string PayloadJson { get; set; } = "{}";

        [Inside("pending", "delivered", "failed")]
        public string State { get; set; } = "pending";

        [Default("0")]
        public long Attempts { get; set; }

        public DateTimeOffset NextAttemptAt { get; set; }

        public string? LeaseToken { get; set; }

        public DateTimeOffset? LeaseExpiresAt { get; set; }

        [Default("0")]
        public long StateVersion { get; set; }

        public DateTimeOffset CreatedAt { get; set; }
    }
}
