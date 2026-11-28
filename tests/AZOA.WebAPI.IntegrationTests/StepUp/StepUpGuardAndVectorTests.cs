using System.Text.Json;
using AZOA.WebAPI.Services.StepUp;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;

namespace AZOA.WebAPI.IntegrationTests.StepUp;

/// <summary>The server-side guard AZOA's own money operations call: block, approve on the device, consume once.</summary>
public sealed class StepUpGuardTests(StepUpTestFactory factory) : IClassFixture<StepUpTestFactory>, IAsyncLifetime
{
    public Task InitializeAsync() => Task.CompletedTask;

    public async Task DisposeAsync() => await factory.DropAsync();

    private static StepUpRequirement Requirement(Guid userId, string amountMinor = "250000", string resourceId = "po-1") => new()
    {
        UserId = userId,
        ActionKind = "payout.release",
        ResourceType = "payout",
        ResourceId = resourceId,
        AmountMinor = amountMinor,
        Currency = "USD",
        Summary = "Release payout",
        Detail = new Dictionary<string, object?> { ["memo"] = "Q4" },
        IdempotencyKey = $"{userId:N}:{resourceId}:{amountMinor}",
    };

    private async Task<StepUpGuardResult> RequireAsync(StepUpRequirement requirement, string? approvalId)
    {
        using var scope = factory.Services.CreateScope();
        return await scope.ServiceProvider.GetRequiredService<IStepUpGuard>().RequireAsync(requirement, approvalId, CancellationToken.None);
    }

    private async Task<string> ApproveOnDeviceAsync(StepUpScenario scenario, string approvalId)
    {
        var request = await scenario.PendingRequestAsync(factory, approvalId);
        using var decided = await scenario.DecideAsync(factory, approvalId, scenario.Device.Sign(request));
        decided.EnsureSuccessStatusCode();
        return approvalId;
    }

    [Fact]
    public async Task Guard_BlocksUntilApproved_ThenConsumesOnce()
    {
        var s = await StepUpScenario.CreateAsync(factory);
        var requirement = Requirement(s.PersonId);

        var blocked = await RequireAsync(requirement, approvalId: null);
        var retried = await RequireAsync(requirement, approvalId: null);
        blocked.Kind.Should().Be(StepUpGuardKind.ApprovalRequired);
        retried.ApprovalId.Should().Be(blocked.ApprovalId, "a retry with the same idempotency key reuses the pending approval");

        var beforeApproval = await RequireAsync(requirement, blocked.ApprovalId);
        beforeApproval.Kind.Should().Be(StepUpGuardKind.Refused, "pending is not approved");

        await ApproveOnDeviceAsync(s, blocked.ApprovalId!);
        var first = await RequireAsync(requirement, blocked.ApprovalId);
        var replay = await RequireAsync(requirement, blocked.ApprovalId);

        first.Kind.Should().Be(StepUpGuardKind.Allowed);
        replay.Kind.Should().Be(StepUpGuardKind.Refused, "an approval is single use");
    }

    [Fact]
    public async Task Guard_ApprovalForDifferentAmount_DoesNotSatisfy()
    {
        var s = await StepUpScenario.CreateAsync(factory);
        var approved = await RequireAsync(Requirement(s.PersonId, amountMinor: "100"), approvalId: null);
        await ApproveOnDeviceAsync(s, approved.ApprovalId!);

        var otherAmount = await RequireAsync(Requirement(s.PersonId, amountMinor: "999999"), approved.ApprovalId);
        var otherResource = await RequireAsync(Requirement(s.PersonId, amountMinor: "100", resourceId: "po-other"), approved.ApprovalId);
        var exact = await RequireAsync(Requirement(s.PersonId, amountMinor: "100"), approved.ApprovalId);

        otherAmount.Kind.Should().Be(StepUpGuardKind.Refused);
        otherResource.Kind.Should().Be(StepUpGuardKind.Refused);
        exact.Kind.Should().Be(StepUpGuardKind.Allowed, "the refusals above must not have spent the approval");
    }

    [Fact]
    public async Task Guard_WithoutEnrolledDevice_FailsClosed()
    {
        var s = await StepUpScenario.CreateAsync(factory, enrolDevice: false);

        var result = await RequireAsync(Requirement(s.PersonId), approvalId: null);

        result.Kind.Should().Be(StepUpGuardKind.DeviceRequired);
    }
}

/// <summary>Cross-implementation vectors emitted by the real noble suites; the fixture's absence is a failure, never a skip.</summary>
public sealed class StepUpNobleVectorTests
{
    private static JsonElement LoadVectors()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "AZOA.WebAPI.csproj")))
            directory = directory.Parent;
        var path = Path.Combine(directory?.FullName ?? "", "tests", "AZOA.WebAPI.IntegrationTests", "StepUp", "Vectors", "approval-vectors.json");
        File.Exists(path).Should().BeTrue($"{path} must be emitted by the authenticator repo's vector generator (plan §9 item 9)");
        return JsonDocument.Parse(File.ReadAllText(path)).RootElement.Clone();
    }

    [Fact]
    public void CanonicalJson_AndDigest_MatchNobleVectors()
    {
        var vectors = LoadVectors();

        foreach (var vector in vectors.GetProperty("canonicalJson").EnumerateArray())
            CanonicalJson.Serialize(vector.GetProperty("input")).Should().Be(vector.GetProperty("canonical").GetString(), vector.ToString());

        foreach (var vector in vectors.GetProperty("digests").EnumerateArray())
            ApprovalEnvelope.Digest(vector.GetProperty("detail")).Should().Be(vector.GetProperty("digest").GetString());
    }

    [Fact]
    public void Verifier_AcceptsNobleSignedEnvelope()
    {
        var vectors = LoadVectors();

        foreach (var envelope in vectors.GetProperty("envelopes").EnumerateArray())
        {
            var result = ApprovalVerifier.Verify(
                envelope.GetProperty("requestCanonical").GetString()!,
                envelope.GetProperty("enrolledKeys").GetRawText(),
                envelope.GetProperty("signatures").GetRawText());

            result.Ok.Should().Be(envelope.GetProperty("valid").GetBoolean(), envelope.ToString());
            if (!result.Ok) result.Code.Should().Be(envelope.GetProperty("expectedCode").GetString());
        }
    }
}
