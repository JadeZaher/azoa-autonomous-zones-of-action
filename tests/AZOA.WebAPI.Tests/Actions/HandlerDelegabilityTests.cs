using AZOA.WebAPI.Interfaces.ActionExecution;
using AZOA.WebAPI.Services.Actions.Handlers;
using FluentAssertions;
using Xunit;

namespace AZOA.WebAPI.Tests.Actions;

/// <summary>Every workflow node handler in the assembly (public, internal or a decorator) must be classified for delegability, and value movers never delegable.</summary>
public sealed class HandlerDelegabilityTests
{
    private static List<Type> ProductionHandlers() =>
        typeof(TransferNodeHandler).Assembly.GetTypes()
            .Where(type => type is { IsClass: true, IsAbstract: false }
                && typeof(IActionNodeHandler).IsAssignableFrom(type))
            .ToList();

    [Fact]
    public void EveryHandler_IsClassified_AndNoMapEntryIsStale()
    {
        var handlers = ProductionHandlers();
        handlers.Should().NotBeEmpty("reflection must find the production handlers");

        var unclassified = handlers.Where(type => !HandlerDelegabilityMap.Classification.ContainsKey(type))
            .Select(type => type.Name).OrderBy(name => name).ToList();
        var stale = HandlerDelegabilityMap.Classification.Keys.Where(type => !handlers.Contains(type))
            .Select(type => type.Name).OrderBy(name => name).ToList();

        unclassified.Should().BeEmpty(
            "every handler needs a HandlerDelegability entry (default NeverDelegable); unclassified: {0}", string.Join(", ", unclassified));
        stale.Should().BeEmpty(
            "map entries without a matching handler are stale; remove: {0}", string.Join(", ", stale));
    }

    [Fact]
    public void ValueAndAuthorityHandlers_AreNeverDelegable()
    {
        foreach (var type in HandlerDelegabilityMap.MustBeNeverDelegable)
        {
            HandlerDelegabilityMap.Classification.Should().ContainKey(type);
            HandlerDelegabilityMap.Classification[type].Should().Be(
                HandlerDelegability.NeverDelegable, "{0} moves value or exercises authority", type.Name);
        }
    }

    [Fact]
    public void ReadDecorator_OnlyWrapsHandlersClassifiedNoValue()
    {
        var wrapped = (IReadOnlyDictionary<AZOA.WebAPI.Models.Actions.ActionNodeType, Type>)typeof(AZOA.WebAPI.Services.Actions.ActionReadRecovery)
            .GetField("Handlers", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!.GetValue(null)!;

        wrapped.Values.Should().NotBeEmpty();
        wrapped.Values.Where(type => HandlerDelegabilityMap.Classification[type] != HandlerDelegability.NoValue)
            .Select(type => type.Name).Should().BeEmpty("ActionReadHandler is NoValue, so it may only wrap NoValue handlers");
    }

    [Fact]
    public void HandlersDeclaringChainCapability_AreNeverDelegable()
    {
        var offenders = ProductionHandlers()
            .Where(type => type != typeof(AZOA.WebAPI.Services.Actions.ActionReadHandler) // forwards the wrapped read handler's flag; ActionReadRecovery.Supports admits reads only
                && HandlerDelegabilityMap.Classification.TryGetValue(type, out var level)
                && level != HandlerDelegability.NeverDelegable
                && type.GetProperty(nameof(IActionNodeHandler.RequiresChainCapability),
                    System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance) is not null)
            .Select(type => type.Name).ToList();

        offenders.Should().BeEmpty("a handler that overrides RequiresChainCapability moves value");
    }
}
