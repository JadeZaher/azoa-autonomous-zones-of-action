using System.Text.Json.Serialization;
using SurrealForge.Client;
using SurrealForge.Client.Schema;

namespace AZOA.WebAPI.Persistence.SurrealDb.Models;

[SurrealTable("email_outbox", Aggregate = "EmailOutbox", Guardrail = "G6 SCHEMAFULL; audit copy of mail sent through a provider")]
[SurrealNote("One row per message handed to a real mail provider. The body is DataProtection-protected and REDACTED (no invite token, claim token or code); the recipient is stored masked. status queued -> sent|failed. See Services/Auth/AGENTS.md section email.")]
[Slice("identity")]
[Index("email_outbox_created", Fields = new[] { "created_at" })]
public sealed partial class EmailOutbox : ISurrealRecord
{
    public const string SchemaNameConst = "email_outbox";
    public string SchemaName => SchemaNameConst;

    public const string StatusQueued = "queued";
    public const string StatusSent = "sent";
    public const string StatusFailed = "failed";

    /// <summary>The message id (Guid N); also the root of the provider idempotency key.</summary>
    [Id] public string Id { get; set; } = string.Empty;
    [JsonPropertyName("kind")] public string Kind { get; set; } = string.Empty;
    [JsonPropertyName("to_masked")] public string ToMasked { get; set; } = string.Empty;
    [JsonPropertyName("subject")] public string Subject { get; set; } = string.Empty;
    [JsonPropertyName("protected_message")] public string ProtectedMessage { get; set; } = string.Empty;
    [JsonPropertyName("provider")] public string Provider { get; set; } = string.Empty;
    [JsonPropertyName("status")] public string Status { get; set; } = StatusQueued;
    [JsonPropertyName("provider_message_id")] public string? ProviderMessageId { get; set; }
    [JsonPropertyName("error_code")] public string? ErrorCode { get; set; }
    [JsonPropertyName("attempts")] public long Attempts { get; set; }
    [JsonPropertyName("created_at")] public DateTimeOffset CreatedAt { get; set; }
    [JsonPropertyName("updated_at")] public DateTimeOffset UpdatedAt { get; set; }
}
