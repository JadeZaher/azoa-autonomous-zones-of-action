namespace AZOA.WebAPI.Models.Actions;

/// <summary>
/// Pre-run disclosure of the value-moving nodes in an action a NON-owner is about to
/// run against themselves (marketplace consent surface). See Services/Actions/AGENTS.md
/// §economic-manifest.
/// </summary>
public class ActionEconomicManifest
{
    /// <summary>Action whose graph this manifest describes.</summary>
    public Guid ActionId { get; set; }

    /// <summary>The published-version hash the manifest was computed against (binds disclosure to the exact graph revision).</summary>
    public string? PublishedVersionHash { get; set; }

    /// <summary>True when at least one value-moving node is present — the run-start consent gate applies.</summary>
    public bool HasEconomicNodes => Entries.Count > 0;

    /// <summary>One entry per value-moving node, in the order the runner would encounter them.</summary>
    public List<ActionEconomicManifestEntry> Entries { get; set; } = new();

    /// <summary>True when at least one step creates, changes or deletes something in the runner's own account.</summary>
    public bool HasAccountEffects => AccountEffects.Count > 0;

    /// <summary>One entry per step that acts on the runner's account (records, wallet entries, bundles), in run order.</summary>
    public List<ActionAccountEffect> AccountEffects { get; set; } = new();

    /// <summary>Plain sentence for the consent screen, e.g. "will create 2 records, delete 1 wallet entry"; null when there are none.</summary>
    public string? AccountEffectsSummary { get; set; }
}

/// <summary>One step that acts as the runner on their own records or wallet entries.</summary>
public class ActionAccountEffect
{
    public Guid NodeId { get; set; }
    public string NodeName { get; set; } = string.Empty;
    public ActionNodeType NodeType { get; set; }

    /// <summary>create | change | delete | move | deploy.</summary>
    public string Effect { get; set; } = string.Empty;

    /// <summary>What it acts on, e.g. "record" or "wallet entry".</summary>
    public string Subject { get; set; } = string.Empty;
}

/// <summary>One value-moving node's declared effect, for pre-run disclosure.</summary>
public class ActionEconomicManifestEntry
{
    public Guid NodeId { get; set; }
    public string NodeName { get; set; } = string.Empty;
    public ActionNodeType NodeType { get; set; }

    /// <summary>Declared destination (recipient address / target chain), best-effort from the node config. Null when the node config carries none.</summary>
    public string? Destination { get; set; }

    /// <summary>Declared amount/total, best-effort from the node config. Null when the node config carries none.</summary>
    public string? Amount { get; set; }
}
