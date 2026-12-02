using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using AZOA.WebAPI.Interfaces;
using AZOA.WebAPI.Interfaces.Stores;
using AZOA.WebAPI.Models.Actions;
using ActionDef = AZOA.WebAPI.Models.Actions.ActionDefinition;

namespace AZOA.WebAPI.Services.Actions.Templates;

/// <summary>Turns catalog templates into public, Active action definitions with stable ids (Builder pattern; see AGENTS.md).</summary>
public static class WorkflowTemplateBuilder
{
    private static readonly JsonSerializerOptions GuideJson = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) },
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    /// <summary>Same input, same id, on every node and every boot.</summary>
    public static Guid StableId(string scope) => new(MD5.HashData(Encoding.UTF8.GetBytes("azoa-workflow-template:" + scope)));

    public static ActionDef Build(WorkflowTemplate template)
    {
        var actionId = StableId(template.Id);
        var nodeIds = template.Steps.ToDictionary(step => step.Key, step => StableId($"{template.Id}:{step.Key}"));
        var action = new ActionDef
        {
            Id = actionId,
            Name = template.Name,
            Description = template.Outcome,
            UserId = WorkflowTemplateCatalog.SystemOwnerId,
            IsPublic = true,
            CreatedDate = new DateTime(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc),
            Nodes = template.Steps.Select(step => new ActionNode
            {
                Id = nodeIds[step.Key],
                ActionId = actionId,
                NodeType = step.NodeType,
                Name = step.Key,
                Config = JsonSerializer.Serialize(step.Config, GuideJson),
                IsEntry = step.IsEntry,
                IsTerminal = step.IsTerminal,
            }).ToList(),
            Edges = template.Edges.Select(edge => new ActionEdge
            {
                Id = StableId($"{template.Id}:{edge.From}>{edge.To}"),
                ActionId = actionId,
                SourceNodeId = nodeIds[edge.From],
                TargetNodeId = nodeIds[edge.To],
                EdgeType = edge.Type,
                Condition = edge.Condition,
            }).ToList(),
            Metadata =
            {
                [WorkflowTemplateCatalog.MetadataTemplateId] = template.Id,
                [WorkflowTemplateCatalog.MetadataGuide] = JsonSerializer.Serialize(Guide(template), GuideJson),
            },
        };
        return action;
    }

    /// <summary>The presentation half the gallery and builder read; keyed by step name.</summary>
    public static object Guide(WorkflowTemplate template) => new
    {
        id = template.Id,
        outcome = template.Outcome,
        complexity = template.Complexity,
        needs = template.Needs,
        currency = "USD",
        situation = template.Situation,
        events = template.FinancialEvents,
        adapt = template.Adapt,
        rules = template.Rules,
        limits = template.Limits,
        unavailable = template.Unavailable,
        steps = template.Steps.ToDictionary(step => step.Key, step => new
        {
            label = step.Label,
            does = step.Does,
            reads = step.Reads,
            makes = step.Makes,
            waitsFor = step.WaitsFor,
            wait = step.Wait?.Mode,
            gateId = step.Wait?.GateId,
            @event = step.Event,
        }),
    };
}

/// <summary>Seeds the catalog at boot, idempotently: an unchanged template is left alone.</summary>
public sealed class WorkflowTemplateSeedHostedService(IServiceScopeFactory scopeFactory, IConfiguration configuration, ILogger<WorkflowTemplateSeedHostedService> logger) : IHostedService
{
    public const string EnabledSetting = "ActionTemplates:SeedEnabled";

    public Task StartAsync(CancellationToken cancellationToken)
        => configuration.GetValue(EnabledSetting, true) ? SeedAsync(cancellationToken) : Task.CompletedTask;

    /// <summary>Upserts every catalog template; callable directly by tests.</summary>
    public async Task SeedAsync(CancellationToken cancellationToken)
    {
        using var scope = scopeFactory.CreateScope();
        var store = scope.ServiceProvider.GetRequiredService<IActionStore>();
        var validator = scope.ServiceProvider.GetRequiredService<IActionDagValidator>();
        var runStore = scope.ServiceProvider.GetRequiredService<IActionRunStore>();
        foreach (var template in WorkflowTemplateCatalog.All)
        {
            var action = WorkflowTemplateBuilder.Build(template);
            var validation = validator.Validate(action, fanOutAsError: true);
            if (!validation.IsValid)
                throw new InvalidOperationException($"Built-in workflow template '{template.Id}' is invalid: {string.Join("; ", validation.Errors)}");
            action.Status = ActionStatus.Active;
            action.PublishedVersionHash = ActionPublishedVersion.ComputeHash(action);

            var existing = await store.GetActionAsync(action.Id, cancellationToken);
            var current = existing.Result;
            // Fail closed: only a definite "not found" means the id is free; any other read error skips this template this boot.
            if (existing.IsError && !existing.Message.Contains("not found", StringComparison.OrdinalIgnoreCase))
            {
                logger.LogWarning("Workflow template {TemplateId} not seeded: its row could not be read ({Message}).", template.Id, existing.Message);
                continue;
            }
            // Only the catalogue's own rows may be rewritten: a row at a catalogue id owned by anyone else is left alone.
            if (current is not null && current.UserId != WorkflowTemplateCatalog.SystemOwnerId)
            {
                logger.LogWarning("Workflow template {TemplateId} not seeded: its id is held by another owner.", template.Id);
                continue;
            }
            if (current is { Status: ActionStatus.Active } && current.PublishedVersionHash == action.PublishedVersionHash
                && current.Metadata.GetValueOrDefault(WorkflowTemplateCatalog.MetadataGuide) == action.Metadata[WorkflowTemplateCatalog.MetadataGuide])
                continue; // unchanged: no write at all

            if (current is not null)
            {
                // The upsert deletes and re-creates child rows, so never do it under a live run.
                var runs = await runStore.GetByActionIdAsync(action.Id, cancellationToken);
                if (runs.IsError || runs.Result is null || runs.Result.Any(run => !run.Status.IsTerminal()))
                {
                    logger.LogWarning("Workflow template {TemplateId} not updated: a run is in flight or its runs could not be read.", template.Id);
                    continue;
                }
                // Compare-and-set on the version: of two instances booting together only one wins and writes.
                if (await store.TryTransitionActionStatusAsync(action.Id, current.Status, current.Status, current.Version, cancellationToken) == 0)
                {
                    logger.LogInformation("Workflow template {TemplateId} is being updated by another instance; skipped.", template.Id);
                    continue;
                }
                action.Version = current.Version + 1;
            }
            var saved = await store.UpsertActionAsync(action, cancellationToken);
            if (saved.IsError)
                logger.LogWarning("Workflow template {TemplateId} could not be seeded: {Message}", template.Id, saved.Message);
        }
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}
