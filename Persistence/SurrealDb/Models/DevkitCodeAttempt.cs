// SPDX-License-Identifier: UNLICENSED

using SurrealForge.Client;
using SurrealForge.Client.Schema;

namespace AZOA.WebAPI.Persistence.SurrealDb.Models;

[SurrealTable("devkit_code_attempt",
    Aggregate = "DevKit pairing-code attempt marker",
    Guardrail = "G6 SCHEMAFULL")]
[SurrealNote("One row per code lookup or decision by a member; a row is removed when the code was found. Rows still present inside the window are wrong guesses. See Services/DevKit/AGENTS.md.")]
[Slice("identity")]
[Index("devkit_code_attempt_member", Fields = new[] { "member_key", "attempted_at" })]
public sealed partial class DevkitCodeAttempt : ISurrealRecord
{
    public const string SchemaNameConst = "devkit_code_attempt";
    public string SchemaName => SchemaNameConst;

    [Id, Required(NotEmpty = true)]
    public string Id { get; set; } = string.Empty;

    /// <summary>The member making the attempt, N-format.</summary>
    [Required(NotEmpty = true)]
    public string MemberKey { get; set; } = string.Empty;

    public DateTimeOffset AttemptedAt { get; set; }
}
