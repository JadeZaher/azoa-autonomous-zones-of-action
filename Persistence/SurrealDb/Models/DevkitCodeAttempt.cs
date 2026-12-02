// SPDX-License-Identifier: UNLICENSED

using SurrealForge.Client;
using SurrealForge.Client.Schema;

namespace AZOA.WebAPI.Persistence.SurrealDb.Models;

[SurrealTable("devkit_code_attempt",
    Aggregate = "DevKit pairing-code attempt counter",
    Guardrail = "G6 SCHEMAFULL")]
[SurrealNote("One counter row per member per fixed time window (key = member id + window number). Incremented by compare-and-set; nothing is written once the ceiling is reached. Swept after the window. See Services/DevKit/AGENTS.md.")]
[Slice("identity")]
public sealed partial class DevkitCodeAttempt : ISurrealRecord
{
    public const string SchemaNameConst = "devkit_code_attempt";
    public string SchemaName => SchemaNameConst;

    /// <summary>Record key: member id (N-format), underscore, window number.</summary>
    [Id, Required(NotEmpty = true)]
    public string Id { get; set; } = string.Empty;

    /// <summary>The member making the attempts, N-format.</summary>
    [Required(NotEmpty = true)]
    public string MemberKey { get; set; } = string.Empty;

    public DateTimeOffset WindowStart { get; set; }

    /// <summary>Counted code entries inside the window; a found code gives its slot back.</summary>
    public long Attempts { get; set; }
}
