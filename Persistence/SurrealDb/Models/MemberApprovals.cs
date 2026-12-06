// SPDX-License-Identifier: UNLICENSED
// Hand-authored SurrealDB POCOs for member approvals and workflow run grants; see Services/Actions/Approvals/AGENTS.md.

#nullable enable

using SurrealForge.Client;
using SurrealForge.Client.Schema;

namespace AZOA.WebAPI.Persistence.SurrealDb.Models
{
    [SurrealTable("member_approval", Aggregate = "MemberApproval (one parked member step of a delegated run, bound to its frozen input hash)", Guardrail = "G6 SCHEMAFULL")]
    [SurrealNote("Id = first 32 hex of SHA-256(run|node|frozen input hash). Created when the step parks (the request row), then decided once by CAS: approved, rejected, expired or preauthorised. It is the audit of every member decision.")]
    [Slice("action")]
    [Index("member_approval_user_status", Fields = new[] { "user_id", "status" })]
    [Index("member_approval_run", Fields = new[] { "run_id" })]
    public partial class MemberApproval : ISurrealRecord
    {
        public const string SchemaNameConst = "member_approval";
        public string SchemaName => SchemaNameConst;

        [Id, Required(NotEmpty = true)]
        public string Id { get; set; } = string.Empty;

        /// <summary>The runner (the only approver in Phase 1), N format.</summary>
        [Required(NotEmpty = true)]
        public string UserId { get; set; } = string.Empty;

        [Required(NotEmpty = true)]
        public string RunId { get; set; } = string.Empty;

        [Required(NotEmpty = true)]
        public string NodeId { get; set; } = string.Empty;

        [Required(NotEmpty = true)]
        public string ExecutionId { get; set; } = string.Empty;

        [Required(NotEmpty = true)]
        public string StepKind { get; set; } = string.Empty;

        [Required(NotEmpty = true)]
        public string ActionId { get; set; } = string.Empty;

        /// <summary>Published version hash the run is bound to; empty for an owner's unpublished draft.</summary>
        public string PublishedVersionHash { get; set; } = string.Empty;

        [Required(NotEmpty = true)]
        public string FrozenInputHash { get; set; } = string.Empty;

        /// <summary>Connector grant that started the run.</summary>
        [Required(NotEmpty = true)]
        public string GrantId { get; set; } = string.Empty;

        [Inside("session", "device")]
        public string Tier { get; set; } = "session";

        [Inside("pending", "approved", "rejected", "expired", "preauthorised")]
        public string Status { get; set; } = "pending";

        /// <summary>Step-up approval requested from the member's device for this step (device tier).</summary>
        public string? DeviceApprovalId { get; set; }

        /// <summary>Digest of the node-authored view the member approved.</summary>
        public string? Digest { get; set; }

        /// <summary><c>session</c>, <c>device:&lt;id&gt;</c>, <c>preauthorisation:&lt;id&gt;</c> or <c>node</c> (expiry).</summary>
        public string? DecidedBy { get; set; }

        public DateTimeOffset CreatedAt { get; set; }
        public DateTimeOffset ExpiresAt { get; set; }
        public DateTimeOffset? DecidedAt { get; set; }
    }

    [SurrealTable("member_step_preauthorisation", Aggregate = "MemberStepPreauthorisation (D3: a member's standing yes for one step kind of one workflow version on one connection)", Guardrail = "G6 SCHEMAFULL")]
    [SurrealNote("Id = first 32 hex of SHA-256(member|grant|action|version hash|kind). Never written for a never-list kind (ActionStepPolicy.CanPreAuthorise); re-checked at admission. A new published hash voids it; revoked_at ends it.")]
    [Slice("action")]
    [Index("member_step_preauthorisation_grant", Fields = new[] { "grant_id" })]
    public partial class MemberStepPreauthorisation : ISurrealRecord
    {
        public const string SchemaNameConst = "member_step_preauthorisation";
        public string SchemaName => SchemaNameConst;

        [Id, Required(NotEmpty = true)]
        public string Id { get; set; } = string.Empty;

        [Required(NotEmpty = true)]
        public string UserId { get; set; } = string.Empty;

        [Required(NotEmpty = true)]
        public string GrantId { get; set; } = string.Empty;

        [Required(NotEmpty = true)]
        public string ActionId { get; set; } = string.Empty;

        [Required(NotEmpty = true)]
        public string ActionName { get; set; } = string.Empty;

        [Required(NotEmpty = true)]
        public string PublishedVersionHash { get; set; } = string.Empty;

        [Required(NotEmpty = true)]
        public string StepKind { get; set; } = string.Empty;

        public DateTimeOffset CreatedAt { get; set; }
        public DateTimeOffset ExpiresAt { get; set; }
        public DateTimeOffset? RevokedAt { get; set; }
    }

    [SurrealTable("workflow_access_grant", Aggregate = "WorkflowAccessGrant (who may run a published workflow besides its owner)", Guardrail = "G6 SCHEMAFULL")]
    [SurrealNote("Id = first 32 hex of SHA-256(action|subject). subject = any-member or member:<id>. A row overrides the legacy run_access/invited_user_ids fields for its subject; revoked_at ends it. Grandfathered rows come from Migrations/20261206_090000 (D1).")]
    [Slice("action")]
    [Index("workflow_access_grant_action", Fields = new[] { "action_id" })]
    public partial class WorkflowAccessGrant : ISurrealRecord
    {
        public const string SchemaNameConst = "workflow_access_grant";
        public string SchemaName => SchemaNameConst;

        [Id, Required(NotEmpty = true)]
        public string Id { get; set; } = string.Empty;

        [Required(NotEmpty = true)]
        public string ActionId { get; set; } = string.Empty;

        /// <summary><c>any-member</c> or <c>member:&lt;N id&gt;</c>.</summary>
        [Required(NotEmpty = true)]
        public string Subject { get; set; } = string.Empty;

        [Inside("workflow.run")]
        public string Permission { get; set; } = "workflow.run";

        [Inside("grandfathered", "invite", "owner")]
        public string Source { get; set; } = "owner";

        [Required(NotEmpty = true)]
        public string GrantedBy { get; set; } = string.Empty;

        public DateTimeOffset GrantedAt { get; set; }
        public DateTimeOffset? RevokedAt { get; set; }
        public string? RevokedBy { get; set; }
    }

    [SurrealTable("step_up_device_audit", Aggregate = "StepUpDeviceAudit (append-only record of device enrolment and removal and whether the member was told)", Guardrail = "G6 SCHEMAFULL; create-only")]
    [SurrealNote("One row per device enrolment or removal request, with the outcome of the member notification (sent, failed, no_address, mail_disabled), because mail delivery is best-effort. Security review R4b.")]
    [Slice("identity")]
    [Index("step_up_device_audit_user", Fields = new[] { "user_id", "occurred_at" })]
    public partial class StepUpDeviceAudit : ISurrealRecord
    {
        public const string SchemaNameConst = "step_up_device_audit";
        public string SchemaName => SchemaNameConst;

        [Id, Required(NotEmpty = true)]
        public string Id { get; set; } = string.Empty;

        [Required(NotEmpty = true)]
        public string UserId { get; set; } = string.Empty;

        [Required(NotEmpty = true)]
        public string DeviceId { get; set; } = string.Empty;

        [Inside("enrolled", "removal_requested")]
        public string Event { get; set; } = "enrolled";

        [Inside("sent", "failed", "no_address", "mail_disabled")]
        public string Notification { get; set; } = "sent";

        public DateTimeOffset OccurredAt { get; set; }
    }
}
