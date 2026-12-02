using AZOA.WebAPI.Interfaces;
using AZOA.WebAPI.Interfaces.Stores;
using AZOA.WebAPI.Models.Responses;
using AZOA.WebAPI.Models.Actions;
using AZOA.WebAPI.Services;
using AZOA.WebAPI.Services.Actions;
using AZOA.WebAPI.Services.Actions.Templates;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Xunit;
using ActionEntity = AZOA.WebAPI.Models.Actions.ActionDefinition;

namespace AZOA.WebAPI.Tests.Actions.Templates;

/// <summary>The seeder's public entry never rewrites what it does not own, what is unchanged, or what is in use.</summary>
public class WorkflowTemplateSeederTests
{
    private readonly Mock<IActionStore> _store = new();
    private readonly Mock<IActionRunStore> _runs = new();

    private Task SeedAsync()
    {
        var services = new ServiceCollection()
            .AddSingleton(_store.Object).AddSingleton(_runs.Object)
            .AddSingleton<IActionDagValidator, ActionDagValidator>().BuildServiceProvider();
        return new WorkflowTemplateSeedHostedService(services.GetRequiredService<IServiceScopeFactory>(),
            new ConfigurationBuilder().Build(), NullLogger<WorkflowTemplateSeedHostedService>.Instance).SeedAsync(CancellationToken.None);
    }

    private static ActionEntity Seeded(WorkflowTemplate template)
    {
        var action = WorkflowTemplateBuilder.Build(template);
        action.Status = ActionStatus.Active;
        action.PublishedVersionHash = ActionPublishedVersion.ComputeHash(action);
        return action;
    }

    [Fact]
    public async Task ReadError_LeavesTheRowUntouched()
    {
        _store.Setup(s => s.GetActionAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new AZOAResult<ActionEntity> { IsError = true, Message = "SurrealActionStore.GetActionAsync failed: connection reset" });

        await SeedAsync();

        _store.Verify(s => s.UpsertActionAsync(It.IsAny<ActionEntity>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task ForeignOwnedRow_IsNeverRewritten()
    {
        _store.Setup(s => s.GetActionAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((Guid id, CancellationToken _) => new AZOAResult<ActionEntity> { Result = new ActionEntity { Id = id, UserId = Guid.NewGuid() } });

        await SeedAsync();

        _store.Verify(s => s.UpsertActionAsync(It.IsAny<ActionEntity>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task SecondPassWithTheSameCatalogue_WritesNothing()
    {
        var stored = WorkflowTemplateCatalog.All.ToDictionary(t => WorkflowTemplateBuilder.StableId(t.Id), Seeded);
        _store.Setup(s => s.GetActionAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((Guid id, CancellationToken _) => new AZOAResult<ActionEntity> { Result = stored[id] });

        await SeedAsync();

        _store.Verify(s => s.UpsertActionAsync(It.IsAny<ActionEntity>(), It.IsAny<CancellationToken>()), Times.Never);
        _store.Verify(s => s.TryTransitionActionStatusAsync(It.IsAny<Guid>(), It.IsAny<ActionStatus>(), It.IsAny<ActionStatus>(), It.IsAny<long>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task ChangedTemplate_WaitsForRunsToFinish_ThenWritesOnlyIfItWinsTheVersionRace()
    {
        var old = Seeded(WorkflowTemplateCatalog.All[0]);
        old.PublishedVersionHash = "older";
        _store.Setup(s => s.GetActionAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((Guid id, CancellationToken _) => id == old.Id
                ? new AZOAResult<ActionEntity> { Result = old }
                : new AZOAResult<ActionEntity> { IsError = true, Message = $"Action {id} not found." });
        _store.Setup(s => s.UpsertActionAsync(It.IsAny<ActionEntity>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((ActionEntity a, CancellationToken _) => new AZOAResult<ActionEntity> { Result = a });
        _store.Setup(s => s.TryTransitionActionStatusAsync(old.Id, It.IsAny<ActionStatus>(), It.IsAny<ActionStatus>(), It.IsAny<long>(), It.IsAny<CancellationToken>())).ReturnsAsync(1);

        _runs.Setup(r => r.GetByActionIdAsync(old.Id, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new AZOAResult<IEnumerable<ActionRun>> { Result = [new ActionRun { Status = ActionRunStatus.Running }] });
        await SeedAsync();
        _store.Verify(s => s.UpsertActionAsync(It.Is<ActionEntity>(a => a.Id == old.Id), It.IsAny<CancellationToken>()), Times.Never);

        _runs.Setup(r => r.GetByActionIdAsync(old.Id, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new AZOAResult<IEnumerable<ActionRun>> { Result = [new ActionRun { Status = ActionRunStatus.Succeeded }] });
        _store.Setup(s => s.TryTransitionActionStatusAsync(old.Id, It.IsAny<ActionStatus>(), It.IsAny<ActionStatus>(), It.IsAny<long>(), It.IsAny<CancellationToken>())).ReturnsAsync(0);
        await SeedAsync();
        _store.Verify(s => s.UpsertActionAsync(It.Is<ActionEntity>(a => a.Id == old.Id), It.IsAny<CancellationToken>()), Times.Never);

        _store.Setup(s => s.TryTransitionActionStatusAsync(old.Id, It.IsAny<ActionStatus>(), It.IsAny<ActionStatus>(), It.IsAny<long>(), It.IsAny<CancellationToken>())).ReturnsAsync(1);
        await SeedAsync();
        _store.Verify(s => s.UpsertActionAsync(It.Is<ActionEntity>(a => a.Id == old.Id), It.IsAny<CancellationToken>()), Times.Once);
    }
}
