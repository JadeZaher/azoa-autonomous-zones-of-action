// SPDX-License-Identifier: UNLICENSED
// Hand-authored SurrealDB POCO for the kyc_submission table.

#nullable enable

using System.Text.Json.Serialization;
using SurrealForge.Client;
using SurrealForge.Client.Schema;
using AZOA.WebAPI.Models.Kyc;

namespace AZOA.WebAPI.Persistence.SurrealDb.Models
{
    [SurrealTable("kyc_submission",
        Aggregate = "KycSubmission (generic identity-verification module)",
        Guardrail = "G6 SCHEMAFULL")]
    [SurrealNote("Provider-agnostic KYC ledger keyed to User. The gate (IKycGateService) reads the most-recent APPROVED submission for a user rather than a denormalized level on the user table, so the shared user schema is untouched.")]
    [SurrealNote("status / provider persist as string enum names (JsonStringEnumConverter) to keep rows human-legible. The active-submission guard queries status IN (PENDING, IN_REVIEW).")]
    [Slice("identity")]
    [Index("kyc_submission_user_id", Fields = new[] { "user_id" })]
    [Index("kyc_submission_status", Fields = new[] { "status" })]
    [Index("kyc_submission_tenant_id", Fields = new[] { "tenant_id" })]
    public partial class KycSubmission : ISurrealRecord
    {
        public const string SchemaNameConst = "kyc_submission";
        public string SchemaName => SchemaNameConst;

        [Id]
        [FieldGroup("Core identity (record id is the Guid('N') of the submission)")]
        [Required(NotEmpty = true)]
        public string Id { get; set; } = string.Empty;

        [FieldGroup("Owner user (Guid('N') hex record link); indexed for owner lookups")]
        [References(typeof(User), Optional = true)]
        public string? UserId { get; set; }

        [References(typeof(User), Optional = true)]
        public string? TenantId { get; set; }

        [Default("0")]
        public long ProviderSelectionVersion { get; set; }

        [Default("0")]
        public long ProviderTrustRevision { get; set; }

        [FieldGroup("Verification provider that owns this submission")]
        [Inside("MANUAL", "VERIFF", "GENERIC_HOSTED", "IDENTOMAT", "DIDIT")]
        [JsonConverter(typeof(JsonStringEnumConverter))]
        public KycProvider Provider { get; set; }

        public string ProviderKey { get; set; } = string.Empty;

        [FieldGroup("Lifecycle status")]
        [Inside("PENDING", "IN_REVIEW", "APPROVED", "REJECTED", "EXPIRED")]
        [JsonConverter(typeof(JsonStringEnumConverter))]
        public KycStatus Status { get; set; }

        [FieldGroup("Review metadata (set by the admin review path)")]
        public string? ReviewerId { get; set; }

        public string? ReviewNotes { get; set; }

        public string? RejectionReason { get; set; }

        /// <summary>Set when a provider suspended a completed approval (status IN_REVIEW); only these rows may be restored.</summary>
        public DateTimeOffset? SuspendedAt { get; set; }

        /// <summary>Why the provider suspended the approval (e.g. <c>provider-status:In Review</c>).</summary>
        public string? SuspensionReason { get; set; }

        [FieldGroup("Provider session linkage (manual provider stamps the user id as a pseudo-session)")]
        public string? ProviderSessionId { get; set; }

        /// <summary>AML lineage established by the authoritative hosted outcome.</summary>
        public string? AmlLineageKey { get; set; }

        public bool HostedVerification { get; set; }

        public bool AcceptsDocumentReferences { get; set; }

        public string? VerificationUrl { get; set; }

        public string? SessionInstructions { get; set; }

        /// <summary>Server-stamped trust envelope; see <c>Services/Kyc/AGENTS.md</c>.</summary>
        public string? ProviderResult { get; set; }

        [FieldGroup("Timestamps")]
        [ReadOnly]
        public DateTimeOffset SubmittedAt { get; set; }

        public DateTimeOffset? ReviewedAt { get; set; }

        public DateTimeOffset? ExpiresAt { get; set; }

        public DateTimeOffset CreatedDate { get; set; }

        public DateTimeOffset? ModifiedDate { get; set; }
    }
}
