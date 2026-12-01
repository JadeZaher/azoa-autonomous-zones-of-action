using System.Text.Json;
using AZOA.WebAPI.IntegrationTests.Factories;
using FluentAssertions;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Xunit;

namespace AZOA.WebAPI.IntegrationTests.Controllers;

/// <summary>GET /api/network reports the mode the chain-call path executes with, through the real host.</summary>
public class NetworkBlockchainModeIntegrationTests : IntegrationTestBase
{
    private readonly AZOATestWebApplicationFactory _factory;

    public NetworkBlockchainModeIntegrationTests(AZOATestWebApplicationFactory factory) : base(factory)
        => _factory = factory;

    private static async Task<string?> ReadBlockchainModeAsync(HttpClient client)
    {
        var response = await client.GetAsync("api/network");
        response.EnsureSuccessStatusCode();
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        return document.RootElement.GetProperty("result").GetProperty("blockchainMode").GetString();
    }

    [Fact]
    public async Task Default_host_reports_live()
    {
        (await ReadBlockchainModeAsync(Client)).Should().Be("live");
    }

    [Fact]
    public async Task Simulated_host_reports_simulated()
    {
        using var simulated = _factory.WithWebHostBuilder(host => host.UseSetting("Blockchain:Mode", "Simulated"));
        using var client = simulated.CreateClient();
        (await ReadBlockchainModeAsync(client)).Should().Be("simulated");
    }
}
