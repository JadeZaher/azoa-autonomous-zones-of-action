using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using AZOA.WebAPI.IntegrationTests.Oidc;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;

namespace AZOA.WebAPI.IntegrationTests.StepUp;

/// <summary>OIDC host plus a capturing HTTP edge for the step-up webhook worker (the only third-party seam faked).</summary>
public sealed class StepUpTestFactory : OidcTestFactory
{
    public const string WebhookUrl = "https://rp.example.test/hooks/stepup";

    /// <summary>Webhook POSTs the worker made, as (Content-Type, body).</summary>
    public ConcurrentQueue<(string ContentType, string Body)> Deliveries { get; } = new();

    /// <summary>Statuses to answer successive deliveries with; empty means 200.</summary>
    public ConcurrentQueue<HttpStatusCode> ScriptedStatuses { get; } = new();

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        base.ConfigureWebHost(builder);
        builder.UseSetting("Webhooks:BaseBackoffSeconds", "1");
        builder.UseSetting("Webhooks:PollSeconds", "1");
        builder.UseSetting("Webhooks:StartupDelaySeconds", "0");
        // The receiver is a reserved name that never resolves; give the SSRF guard a public address so the delivery is attempted.
        builder.ConfigureTestServices(services => services.AddSingleton(_ =>
        {
            var guard = new AZOA.WebAPI.Core.Webhooks.WebhookSsrfGuard();
            guard.UseResolver(_ => [System.Net.IPAddress.Parse("8.8.8.8")]);
            return guard;
        }));
        // Only the webhook transport is captured; every other named client (notably the SurrealDB SDK's) stays real.
        builder.ConfigureTestServices(services => services.AddHttpClient(AZOA.WebAPI.Services.Webhooks.WebhookOptions.HttpClientName)
            .ConfigurePrimaryHttpMessageHandler(() => new Handler(this)));
    }

    private sealed class Handler(StepUpTestFactory owner) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var body = request.Content is null ? "" : await request.Content.ReadAsStringAsync(cancellationToken);
            owner.Deliveries.Enqueue((request.Content?.Headers.ContentType?.MediaType ?? "", body));
            return new HttpResponseMessage(owner.ScriptedStatuses.TryDequeue(out var status) ? status : HttpStatusCode.OK);
        }
    }
}

/// <summary>A person, a tenant with an OIDC client, the tenant's step-up API key, and (optionally) an enrolled device.</summary>
public sealed class StepUpScenario
{
    public required Guid PersonId { get; init; }
    public required Guid TenantId { get; init; }
    public required string ClientId { get; init; }
    public required string Sub { get; init; }
    public required HttpClient Person { get; init; }
    public required HttpClient Rp { get; init; }
    public required SimulatedDevice Device { get; init; }

    public static async Task<StepUpScenario> CreateAsync(OidcTestFactory factory, bool enrolDevice = true, string? webhookUrl = null,
        string apiKeyScopes = "stepup:request")
    {
        var tenantId = await OidcFlow.SeedUserAsync(factory.Services);
        var personId = await OidcFlow.SeedUserAsync(factory.Services);
        var clientId = await OidcFlow.SeedClientAsync(factory.Services, tenantId: tenantId, stepUpWebhookUrl: webhookUrl);
        var person = factory.CreateSessionClient(personId);

        // the RP learns the pairwise sub exactly as a real site does: through a sign-in
        using var protocol = factory.CreateProtocolClient();
        var verifier = OidcFlow.NewVerifier();
        var (code, _) = await OidcFlow.CodeAsync(protocol, person, clientId, verifier);
        var sub = OidcFlow.Read((await OidcFlow.TokensAsync(protocol, clientId, code, verifier)).GetProperty("id_token").GetString()!).Subject;

        await factory.GrantStoredRoleAsync(tenantId, AZOA.WebAPI.Core.AzoaDappRoles.Manager);
        var tenantSession = factory.CreateSessionClient(tenantId);
        using var minted = await tenantSession.PostAsJsonAsync("api/apikey", new { name = "stepup-rp", scopes = apiKeyScopes });
        minted.EnsureSuccessStatusCode();
        var rawKey = (await minted.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("result").GetProperty("key").GetString()!;

        var scenario = new StepUpScenario
        {
            PersonId = personId, TenantId = tenantId, ClientId = clientId, Sub = sub,
            Person = person, Rp = factory.CreateApiKeyClient(rawKey), Device = new SimulatedDevice(),
        };
        if (enrolDevice) await scenario.EnrolAsync(factory);
        return scenario;
    }

    /// <summary>First device: a fresh first-party session mints a token, the device redeems it.</summary>
    public async Task EnrolAsync(OidcTestFactory factory)
    {
        using var tokenResponse = await Person.PostAsJsonAsync("api/stepup/enrolment-tokens", new { });
        tokenResponse.EnsureSuccessStatusCode();
        var token = Pick(await tokenResponse.Content.ReadFromJsonAsync<JsonElement>(), "token", "enrolmentToken");
        using var anonymous = factory.CreateClient();
        using var enrolled = await anonymous.PostAsJsonAsync("api/stepup/devices",
            new { enrolmentToken = token, label = "test phone", keys = Device.EnrolmentKeys() });
        enrolled.EnsureSuccessStatusCode();
        var body = await enrolled.Content.ReadFromJsonAsync<JsonElement>();
        Device.DeviceId = Pick(body, "deviceId");
        Device.DeviceToken = Pick(body, "deviceToken");
    }

    public object ApprovalBody(string actionKind = "order.refund", string amountMinor = "250000", string resourceId = "po-1") => new
    {
        clientId = ClientId,
        sub = Sub,
        actionKind,
        summary = "Release payout",
        amount = new { minorUnits = amountMinor, currency = "USD" },
        resourceType = "payout",
        resourceId,
        detail = new { memo = "Q4 \"settlement\" / ü" },
    };

    public async Task<string> CreateApprovalAsync(object? body = null, string? idempotencyKey = null)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "api/stepup/approvals") { Content = JsonContent.Create(body ?? ApprovalBody()) };
        request.Headers.Add("Idempotency-Key", idempotencyKey ?? Guid.NewGuid().ToString("N"));
        using var response = await Rp.SendAsync(request);
        if (response.StatusCode != HttpStatusCode.Created)
            throw new InvalidOperationException($"create approval: {(int)response.StatusCode} {await response.Content.ReadAsStringAsync()}");
        return Pick(await response.Content.ReadFromJsonAsync<JsonElement>(), "requestId");
    }

    /// <summary>The device polls: returns the pending request object it must sign.</summary>
    public async Task<JsonElement> PendingRequestAsync(OidcTestFactory factory, string requestId)
    {
        using var device = DeviceClient(factory);
        var list = await device.GetFromJsonAsync<JsonElement>($"api/stepup/devices/{Device.DeviceId}/approvals");
        var items = list.ValueKind == JsonValueKind.Array ? list : list.GetProperty("approvals");
        return items.EnumerateArray().Single(a => a.GetProperty("requestId").GetString() == requestId).Clone();
    }

    public HttpClient DeviceClient(OidcTestFactory factory)
    {
        var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add("X-Azoa-Device-Token", Device.DeviceToken);
        return client;
    }

    public async Task<HttpResponseMessage> DecideAsync(OidcTestFactory factory, string requestId, object signatures)
    {
        using var device = DeviceClient(factory);
        return await device.PostAsJsonAsync($"api/stepup/approvals/{requestId}/decision", new { signatures });
    }

    public async Task<string> StatusAsync(string requestId)
        => Pick(await Rp.GetFromJsonAsync<JsonElement>($"api/stepup/approvals/{requestId}"), "status");

    public static string Pick(JsonElement body, params string[] names)
    {
        foreach (var name in names)
        {
            if (body.TryGetProperty(name, out var direct)) return direct.GetString()!;
            if (body.TryGetProperty("result", out var wrapped) && wrapped.TryGetProperty(name, out var inner)) return inner.GetString()!;
        }
        throw new InvalidOperationException($"none of [{string.Join(',', names)}] in {body}");
    }
}
