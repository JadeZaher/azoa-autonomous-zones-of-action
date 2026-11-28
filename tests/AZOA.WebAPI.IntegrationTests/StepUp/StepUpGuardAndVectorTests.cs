using System.Text.Json;
using System.Text.Json.Nodes;
using AZOA.WebAPI.Models.StepUp;
using AZOA.WebAPI.Services.StepUp;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;

namespace AZOA.WebAPI.IntegrationTests.StepUp;

/// <summary>The server-side guard AZOA's own money operations call: block, approve on the device, consume once.</summary>
public sealed class StepUpGuardTests(StepUpTestFactory factory) : IClassFixture<StepUpTestFactory>, IAsyncLifetime
{
    private const string TenantA = "f00dfeedf00dfeedf00dfeedf00dfeed";
    private const string TenantB = "baadc0debaadc0debaadc0debaadc0de";

    public Task InitializeAsync() => Task.CompletedTask;

    public Task DisposeAsync() => Task.CompletedTask;

    private static StepUpRequirement Requirement(Guid userId, string amountMinor = "250000", string resourceId = "po-1",
        string tenant = TenantA, JsonObject? detail = null) => new(
            userId, tenant, "payout.release", "payout", resourceId, amountMinor, "USD", "Release payout",
            detail ?? new JsonObject { ["memo"] = "Q4" }, $"{userId:N}:{resourceId}:{amountMinor}:{tenant}");

    private async Task<StepUpGuardResult> RequireAsync(StepUpRequirement requirement, string? approvalId)
    {
        using var scope = factory.Services.CreateScope();
        return await scope.ServiceProvider.GetRequiredService<IStepUpGuard>().RequireAsync(requirement, approvalId, CancellationToken.None);
    }

    private async Task ApproveOnDeviceAsync(StepUpScenario scenario, string approvalId)
    {
        var request = await scenario.PendingRequestAsync(factory, approvalId);
        using var decided = await scenario.DecideAsync(factory, approvalId, scenario.Device.Sign(request));
        decided.EnsureSuccessStatusCode();
    }

    [Fact]
    public async Task Guard_BlocksUntilApproved_ThenConsumesOnce()
    {
        var s = await StepUpScenario.CreateAsync(factory);
        var requirement = Requirement(s.PersonId);

        var blocked = await RequireAsync(requirement, approvalId: null);
        var retried = await RequireAsync(requirement, approvalId: null);
        blocked.Outcome.Should().Be(StepUpGuardOutcome.ApprovalRequired);
        retried.ApprovalId.Should().Be(blocked.ApprovalId, "a retry with the same idempotency key reuses the pending approval");

        (await RequireAsync(requirement, blocked.ApprovalId)).Outcome.Should().Be(StepUpGuardOutcome.Refused, "pending is not approved");

        await ApproveOnDeviceAsync(s, blocked.ApprovalId!);
        var first = await RequireAsync(requirement, blocked.ApprovalId);
        var replay = await RequireAsync(requirement, blocked.ApprovalId);

        first.Outcome.Should().Be(StepUpGuardOutcome.Allowed);
        first.Digest.Should().StartWith("sha3-256:", "the guard returns the digest the person signed so the caller can re-derive it");
        replay.Outcome.Should().Be(StepUpGuardOutcome.Allowed, "a retry of the SAME request replays the idempotent admission instead of stranding the caller");
        replay.Digest.Should().Be(first.Digest);

        var otherRequest = requirement with { IdempotencyKey = requirement.IdempotencyKey + ":another-operation" };
        (await RequireAsync(otherRequest, blocked.ApprovalId)).Outcome
            .Should().Be(StepUpGuardOutcome.Refused, "a consumed approval never authorises a different request, even with identical amounts");
        (await RequireAsync(Requirement(s.PersonId, amountMinor: "1"), blocked.ApprovalId)).Outcome.Should().Be(StepUpGuardOutcome.Refused);
    }

    [Fact]
    public async Task Guard_ApprovalForDifferentAmountResourceTenantOrDetail_DoesNotSatisfyAndIsNotSpent()
    {
        var s = await StepUpScenario.CreateAsync(factory);
        var approved = await RequireAsync(Requirement(s.PersonId, amountMinor: "100"), approvalId: null);
        await ApproveOnDeviceAsync(s, approved.ApprovalId!);

        var refused = new[]
        {
            Requirement(s.PersonId, amountMinor: "999999"),
            Requirement(s.PersonId, amountMinor: "100", resourceId: "po-other"),
            Requirement(s.PersonId, amountMinor: "100", tenant: TenantB),
            Requirement(s.PersonId, amountMinor: "100", detail: new JsonObject { ["memo"] = "a different destination" }),
        };
        foreach (var requirement in refused)
            (await RequireAsync(requirement, approved.ApprovalId)).Outcome.Should().Be(StepUpGuardOutcome.Refused);

        (await RequireAsync(Requirement(s.PersonId, amountMinor: "100"), approved.ApprovalId)).Outcome
            .Should().Be(StepUpGuardOutcome.Allowed, "the refusals above must not have spent the approval");
    }

    [Fact]
    public async Task Guard_RejectsAnUnsignableDetail_BeforeAnyApprovalExists()
    {
        var s = await StepUpScenario.CreateAsync(factory);
        var lines = new JsonArray(Enumerable.Range(0, StepUpGuard.MaxLines + 1).Select(i => (JsonNode)new JsonObject { ["lineId"] = $"l{i}" }).ToArray());

        (await RequireAsync(Requirement(s.PersonId, detail: new JsonObject { ["lines"] = lines }), null)).Outcome
            .Should().Be(StepUpGuardOutcome.DetailRejected, "more than 50 lines are split into batchId#1/n parts, never truncated");
        (await RequireAsync(Requirement(s.PersonId, detail: new JsonObject { ["fee"] = 1.5 }), null)).Outcome
            .Should().Be(StepUpGuardOutcome.DetailRejected, "floats are not canonical");
        (await RequireAsync(Requirement(s.PersonId, tenant: ""), null)).Outcome
            .Should().Be(StepUpGuardOutcome.DetailRejected, "the tenant is required in every signed detail");
    }

    [Fact]
    public async Task Guard_WithoutEnrolledDevice_FailsClosed()
    {
        var s = await StepUpScenario.CreateAsync(factory, enrolDevice: false);

        (await RequireAsync(Requirement(s.PersonId), approvalId: null)).Outcome.Should().Be(StepUpGuardOutcome.DeviceRequired);
    }

    [Fact]
    public async Task RelyingPartyApproval_IsSignedForTheClientsTenant_AndRpDetailCannotOverrideIt()
    {
        var s = await StepUpScenario.CreateAsync(factory);
        var body = JsonSerializer.SerializeToNode(s.ApprovalBody())!.AsObject();
        body["detail"] = new JsonObject { ["tenant"] = TenantB, ["memo"] = "rp tries to name another tenant" };

        var requestId = await s.CreateApprovalAsync(body);
        var pending = await s.PendingRequestAsync(factory, requestId);

        pending.GetProperty("action").GetProperty("detail").GetProperty("tenant").GetString()
            .Should().Be(s.TenantId.ToString("N"), "the tenant is server-bound from the client registry, never relying-party supplied");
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
        File.Exists(path).Should().BeTrue($"{path} must be emitted by Vectors/emit-vectors.mts from the authenticator repo");
        return JsonDocument.Parse(File.ReadAllText(path)).RootElement.Clone();
    }

    [Fact]
    public void CanonicalJson_AndDigest_MatchNobleVectors()
    {
        var vectors = LoadVectors();

        foreach (var vector in vectors.GetProperty("canonicalJson").EnumerateArray())
            StepUpCanonicalJson.Serialize(JsonNode.Parse(vector.GetProperty("input").GetRawText()))
                .Should().Be(vector.GetProperty("canonical").GetString(), vector.GetProperty("name").GetString());

        foreach (var vector in vectors.GetProperty("digests").EnumerateArray())
        {
            var detail = JsonNode.Parse(vector.GetProperty("detail").GetRawText())!;
            StepUpCanonicalJson.Serialize(detail).Should().Be(vector.GetProperty("canonical").GetString());
            ApprovalEnvelope.DigestDetail(detail).Should().Be(vector.GetProperty("digest").GetString(), vector.GetProperty("name").GetString());
        }
    }

    [Fact]
    public void CanonicalJson_RejectsWhatTheReferenceRejects()
    {
        foreach (var vector in LoadVectors().GetProperty("rejected").EnumerateArray())
        {
            var node = JsonNode.Parse(vector.GetProperty("inputText").GetString()!);
            var encode = () => StepUpCanonicalJson.Serialize(node);
            encode.Should().Throw<FormatException>(vector.GetProperty("name").GetString());
        }
    }

    [Fact]
    public void Verifier_AgreesWithNobleOnEveryEnvelope_IncludingTenantSwaps()
    {
        var vectors = LoadVectors();
        var enrolled = vectors.GetProperty("enrolledKeys").EnumerateArray()
            .Select(key => new EnrolledKey(key.GetProperty("alg").GetString()!, key.GetProperty("keyId").GetString()!,
                Convert.FromBase64String(key.GetProperty("publicKey").GetString()!.Replace('-', '+').Replace('_', '/').PadRight(
                    (key.GetProperty("publicKey").GetString()!.Length + 3) / 4 * 4, '='))))
            .ToList();
        var required = vectors.GetProperty("requiredAlgorithms").EnumerateArray().Select(a => a.GetString()!).ToList();
        var verifier = new ApprovalVerifier([new Es256Suite(), new MlDsa65Suite()]);

        foreach (var envelope in vectors.GetProperty("envelopes").EnumerateArray())
        {
            var signatures = envelope.GetProperty("signatures").Deserialize<List<SignatureEntryDto>>(new JsonSerializerOptions(JsonSerializerDefaults.Web))!;

            var failure = verifier.Verify(envelope.GetProperty("requestCanonical").GetString()!, enrolled, required, signatures,
                envelope.GetProperty("nowSeconds").GetInt64());

            failure.Should().Be(envelope.GetProperty("expectedCode").ValueKind == JsonValueKind.Null ? null : envelope.GetProperty("expectedCode").GetString(),
                envelope.GetProperty("name").GetString());
        }
    }
}
