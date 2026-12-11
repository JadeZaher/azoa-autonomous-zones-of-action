// SPDX-License-Identifier: UNLICENSED
// Hand-authored SurrealDB POCOs for browser Web Push subscriptions and user notification channel preferences.

#nullable enable

using SurrealForge.Client;
using SurrealForge.Client.Schema;

namespace AZOA.WebAPI.Persistence.SurrealDb.Models
{
    [SurrealTable("push_subscription",
        Aggregate = "PushSubscriptionRecord (per-user browser Web Push subscriptions)",
        Guardrail = "G6 SCHEMAFULL")]
    [SurrealNote("Id = first 32 hex of SHA-256(user_id|endpoint). Upserted per user+endpoint and deleted on 404/410 push feedback or user revoke.")]
    [Slice("identity")]
    [Index("push_subscription_user", Fields = new[] { "user_id" })]
    public partial class PushSubscriptionRecord : ISurrealRecord
    {
        public const string SchemaNameConst = "push_subscription";
        public string SchemaName => SchemaNameConst;

        [Id, Required(NotEmpty = true)]
        public string Id { get; set; } = string.Empty;

        [Required(NotEmpty = true)]
        public string UserId { get; set; } = string.Empty;

        [Required(NotEmpty = true)]
        public string Endpoint { get; set; } = string.Empty;

        [Required(NotEmpty = true)]
        public string P256dh { get; set; } = string.Empty;

        [Required(NotEmpty = true)]
        public string Auth { get; set; } = string.Empty;

        public string? UserAgent { get; set; }

        public DateTimeOffset CreatedAt { get; set; }

        public DateTimeOffset UpdatedAt { get; set; }

        public DateTimeOffset? LastSuccessAt { get; set; }

        public DateTimeOffset? LastFailureAt { get; set; }

        [Default("0")]
        public int FailureCount { get; set; }
    }

    [SurrealTable("user_notification_preferences",
        Aggregate = "UserNotificationPreference (per-user email/push notification opt-ins and UTC quiet hours)",
        Guardrail = "G6 SCHEMAFULL")]
    [SurrealNote("Id = user_id (Guid N format). Stores member opt-ins for email alerts, Web Push delivery, and optional UTC quiet hours window.")]
    [Slice("identity")]
    [Index("user_notification_preferences_user", Fields = new[] { "user_id" }, Unique = true)]
    public partial class UserNotificationPreference : ISurrealRecord
    {
        public const string SchemaNameConst = "user_notification_preferences";
        public string SchemaName => SchemaNameConst;

        [Id, Required(NotEmpty = true)]
        public string Id { get; set; } = string.Empty;

        [Required(NotEmpty = true)]
        public string UserId { get; set; } = string.Empty;

        [Default("true")]
        public bool EmailEnabled { get; set; } = true;

        [Default("true")]
        public bool WebPushEnabled { get; set; } = true;

        [Default("true")]
        public bool SecurityAlertsEmail { get; set; } = true;

        [Default("true")]
        public bool WorkflowUpdatesPush { get; set; } = true;

        public int? QuietHoursStartUtc { get; set; }

        public int? QuietHoursEndUtc { get; set; }

        public DateTimeOffset UpdatedAt { get; set; }
    }
}
