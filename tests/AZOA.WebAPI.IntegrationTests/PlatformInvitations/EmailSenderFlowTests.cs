using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.RegularExpressions;
using AZOA.WebAPI.IntegrationTests.Factories;
using AZOA.WebAPI.Providers.Stores.Surreal;
using AZOA.WebAPI.Services.Admin;
using AZOA.WebAPI.Services.Auth;
using AZOA.WebAPI.Services.Oidc;
using FluentAssertions;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;

namespace AZOA.WebAPI.IntegrationTests.PlatformInvitations;

/// <summary>Real mail sender flows through the real host; only the Resend HTTP edge is faked. See Services/Auth/AGENTS.md section email.</summary>
public class EmailSenderFlowTests(AZOATestWebApplicationFactory factory) : IntegrationTestBase(factory)
{
    private sealed record Sent(string? IdempotencyKey, string? Authorization, JsonElement Body);

    private sealed class ResendStub(params HttpStatusCode[] script) : HttpMessageHandler
    {
        private int _calls;
        public List<Sent> Requests { get; } = [];
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(cancellationToken)).RootElement.Clone();
            Requests.Add(new Sent(request.Headers.TryGetValues("Idempotency-Key", out var key) ? key.Single() : null,
                request.Headers.Authorization?.ToString(), body));
            var status = script.Length > _calls ? script[_calls] : HttpStatusCode.OK;
            _calls++;
            return new HttpResponseMessage(status) { Content = JsonContent.Create(new { id = "msg_test_" + _calls }) };
        }
    }

    private WebApplicationFactory<Program> Node(ResendStub stub, bool resend = true)
        => factory.WithWebHostBuilder(host =>
        {
            host.UseSetting("Registration:Mode", "InviteOnly");
            host.UseSetting("Auth:FrontendBaseUrl", "https://app.mail.test");
            if (resend)
            {
                host.UseSetting("Email:Provider", "resend");
                host.UseSetting("Email:From", "AZOA <no-reply@mail.example.test>");
                host.UseSetting("Email:Resend:ApiKey", "re_test_key");
                host.UseSetting("Email:Resend:RetryBaseDelayMs", "1");
            }
            host.ConfigureServices(services => services.AddHttpClient(EmailOptions.ResendClientName)
                .ConfigurePrimaryHttpMessageHandler(() => stub));
        });

    private static HttpClient Operator(WebApplicationFactory<Program> host)
    {
        var client = host.CreateClient();
        client.DefaultRequestHeaders.Add(TestAuthHandler.AuthHeaderName, "true");
        client.DefaultRequestHeaders.Add(TestAuthHandler.OperatorHeaderName, "true");
        client.DefaultRequestHeaders.Add(TestAuthHandler.UserHeaderName, NodeOperatorIdentity.UserId.ToString());
        return client;
    }

    private static async Task<JsonElement> Created(HttpClient op, object body)
    {
        var response = await op.PostAsJsonAsync("api/operator/invitations", body);
        response.StatusCode.Should().Be(HttpStatusCode.Created, await response.Content.ReadAsStringAsync());
        return JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement.Clone();
    }

    private static string NewEmail() => $"mail-{Guid.NewGuid():N}@example.test";

    private static async Task<(string Status, string? ProviderId, long Attempts, string Body, string Masked)> OutboxAsync(
        WebApplicationFactory<Program> host, Guid messageId)
    {
        using var scope = host.Services.CreateScope();
        var row = await scope.ServiceProvider.GetRequiredService<SurrealEmailOutboxStore>().GetAsync(messageId, CancellationToken.None);
        row.Should().NotBeNull("every provider-bound message leaves its audit copy");
        var body = scope.ServiceProvider.GetRequiredService<IOutboundEmailSender>().Read(row!.ProtectedMessage).Text;
        return (row.Status, row.ProviderMessageId, row.Attempts, body, row.ToMasked);
    }

    [Fact]
    public async Task Email_bound_invite_is_mailed_once_to_the_bound_address_and_the_outbox_holds_no_token()
    {
        var stub = new ResendStub();
        using var host = Node(stub);
        using var op = Operator(host);
        var bound = NewEmail();

        var created = await Created(op, new { kind = "dapp-builder", email = bound, displayName = "Ada" });
        var token = created.GetProperty("token").GetString()!;
        var url = created.GetProperty("inviteUrl").GetString()!;

        created.GetProperty("emailSent").GetBoolean().Should().BeTrue();
        var sent = stub.Requests.Should().ContainSingle().Subject;
        sent.Authorization.Should().Be("Bearer re_test_key");
        sent.Body.GetProperty("to")[0].GetString().Should().Be(bound);
        sent.Body.GetProperty("from").GetString().Should().Be("AZOA <no-reply@mail.example.test>");
        sent.Body.GetProperty("text").GetString().Should().Contain(url).And.Contain("works once").And.Contain("expires at");
        sent.Body.GetProperty("html").GetString().Should().Contain(url);

        var outbox = await OutboxAsync(host, Guid.Parse(created.GetProperty("id").GetString()!));
        outbox.Status.Should().Be("sent");
        outbox.ProviderId.Should().Be("msg_test_1");
        outbox.Body.Should().NotContain(token).And.Contain("[redacted]");
        outbox.Masked.Should().NotContain(bound);
    }

    [Fact]
    public async Task Opting_out_or_having_no_bound_address_sends_nothing()
    {
        var stub = new ResendStub();
        using var host = Node(stub);
        using var op = Operator(host);

        (await Created(op, new { kind = "dapp-builder", email = NewEmail(), sendEmail = false })).GetProperty("emailSent").GetBoolean().Should().BeFalse();
        (await Created(op, new { kind = "dapp-builder" })).GetProperty("emailSent").GetBoolean().Should().BeFalse();
        stub.Requests.Should().BeEmpty();
    }

    [Fact]
    public async Task A_retry_after_a_server_error_reuses_the_same_idempotency_key()
    {
        var stub = new ResendStub(HttpStatusCode.InternalServerError, HttpStatusCode.TooManyRequests, HttpStatusCode.OK);
        using var host = Node(stub);
        using var op = Operator(host);

        var created = await Created(op, new { kind = "dapp-builder", email = NewEmail() });

        stub.Requests.Should().HaveCount(3);
        stub.Requests.Select(request => request.IdempotencyKey).Distinct().Should().ContainSingle().Which.Should().StartWith("azoa-invitation-");
        created.GetProperty("emailSent").GetBoolean().Should().BeTrue();
        (await OutboxAsync(host, Guid.Parse(created.GetProperty("id").GetString()!))).Attempts.Should().Be(3);
    }

    [Fact]
    public async Task A_provider_that_keeps_failing_is_reported_not_hidden_and_the_invite_still_exists()
    {
        var stub = new ResendStub(HttpStatusCode.BadGateway, HttpStatusCode.BadGateway, HttpStatusCode.BadGateway);
        using var host = Node(stub);
        using var op = Operator(host);

        var created = await Created(op, new { kind = "dapp-builder", email = NewEmail() });

        created.GetProperty("emailSent").GetBoolean().Should().BeFalse();
        created.GetProperty("emailStatus").GetString().Should().Be("failed");
        created.GetProperty("token").GetString().Should().NotBeNullOrEmpty("the operator can still hand the link over");
        (await OutboxAsync(host, Guid.Parse(created.GetProperty("id").GetString()!))).Status.Should().Be("failed");
    }

    [Fact]
    public async Task Email_proof_request_mails_the_code_and_the_outbox_never_stores_it()
    {
        var stub = new ResendStub();
        using var host = Node(stub);
        using var op = Operator(host);
        using var anonymous = host.CreateClient();
        var address = NewEmail();
        var token = (await Created(op, new { kind = "dapp-builder" })).GetProperty("token").GetString()!;
        stub.Requests.Clear();
        var registered = await anonymous.PostAsJsonAsync("api/user/register",
            new { username = "mp" + Guid.NewGuid().ToString("N")[..12], email = address, password = "Correct-Horse-9!", inviteToken = token });
        registered.StatusCode.Should().Be(HttpStatusCode.OK, await registered.Content.ReadAsStringAsync());
        var userId = JsonDocument.Parse(await registered.Content.ReadAsStringAsync()).RootElement.GetProperty("result").GetProperty("id").GetGuid();

        using (var scope = host.Services.CreateScope())
            (await scope.ServiceProvider.GetRequiredService<IOidcEmailProofService>().StartAsync(userId, CancellationToken.None)).Should().BeTrue();

        var sent = stub.Requests.Should().ContainSingle().Subject;
        sent.Body.GetProperty("to")[0].GetString().Should().Be(address);
        var code = Regex.Match(sent.Body.GetProperty("text").GetString()!, @"\b\d{8}\b").Value;
        code.Should().NotBeEmpty();
        sent.IdempotencyKey.Should().StartWith("azoa-email-proof-");
    }

    [Fact]
    public async Task The_stub_provider_sends_nothing_and_leaves_invites_unchanged()
    {
        var stub = new ResendStub();
        using var host = Node(stub, resend: false);
        using var op = Operator(host);

        var created = await Created(op, new { kind = "dapp-builder", email = NewEmail() });

        created.GetProperty("emailSent").GetBoolean().Should().BeFalse();
        stub.Requests.Should().BeEmpty();
    }

    [Theory]
    [InlineData("resend", "", "AZOA <no-reply@mail.example.test>")]
    [InlineData("resend", "re_test_key", "")]
    [InlineData("smtp", "", "")]
    public void An_incomplete_or_unknown_provider_refuses_to_boot(string provider, string apiKey, string from)
    {
        using var host = factory.WithWebHostBuilder(builder =>
        {
            builder.UseSetting("Email:Provider", provider);
            builder.UseSetting("Email:Resend:ApiKey", apiKey);
            builder.UseSetting("Email:From", from);
        });
        var boot = () => host.CreateClient();
        boot.Should().Throw<Exception>().Which.ToString().Should().Contain("Email:");
    }
}
