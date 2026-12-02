// SPDX-License-Identifier: UNLICENSED

using SurrealForge.Client;
using SurrealForge.Client.Schema;

namespace AZOA.WebAPI.Persistence.SurrealDb.Models;

[SurrealTable("member_authoring_counter",
    Aggregate = "Per-member authoring caps (workflows, publishes, blueprints, step presets)",
    Guardrail = "G6 SCHEMAFULL")]
[SurrealNote("One row per (member, kind), changed only by a version compare-and-set so parallel callers cannot exceed a cap. Rows are never deleted with the workflows they count, so delete-and-recreate does not reset a cap. See Managers/AGENTS.md §member-authoring.")]
[Slice("identity")]
public sealed partial class MemberAuthoringCounter : ISurrealRecord
{
    public const string SchemaNameConst = "member_authoring_counter";
    public string SchemaName => SchemaNameConst;

    /// <summary>Record key <c>{user N-format}_{kind}</c>.</summary>
    [Id, Required(NotEmpty = true)]
    public string Id { get; set; } = string.Empty;

    [Required(NotEmpty = true)]
    public string UserId { get; set; } = string.Empty;

    [Inside("workflow", "publish", "blueprint", "preset")]
    public string Kind { get; set; } = "workflow";

    public long Count { get; set; }

    /// <summary>Start of the current window for windowed kinds (publish); otherwise the row's creation time.</summary>
    public DateTimeOffset WindowStart { get; set; }

    public long Version { get; set; }
}
