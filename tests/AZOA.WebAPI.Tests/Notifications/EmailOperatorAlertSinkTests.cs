// SPDX-License-Identifier: UNLICENSED

using AZOA.WebAPI.Models;
using AZOA.WebAPI.Services.Auth;
using AZOA.WebAPI.Services.Notifications;
using FluentAssertions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;

namespace AZOA.WebAPI.Tests.Notifications;

public sealed class EmailOperatorAlertSinkTests
{
    [Fact]
    public async Task SendAsync_WhenOperatorEmailUnset_NoOpsCleanly()
    {
        var sender = new RecordingEmailSender();
        var sink = CreateSink(sender, operatorEmail: null);

        await sink.SendAsync(new OperatorAlert("k1", "critical", "Circuit open", "Environment test opened."));
        await sink.SendAsync(new OperatorAlert("k2", "warning", "Burst", "Signature burst."));

        sender.Sent.Should().BeEmpty();
    }

    [Fact]
    public async Task SendAsync_WhenConfigured_SendsAlertWithoutSecrets()
    {
        var sender = new RecordingEmailSender();
        var sink = CreateSink(sender, operatorEmail: "ops@example.invalid");

        await sink.SendAsync(new OperatorAlert(
            Key: "commerce-breaker-open:test",
            Severity: "critical",
            Title: "Commerce broker key circuit OPEN (test)",
            Summary: "The commerce node goods circuit opened for environment 'test' (stripe_auth_rejected)."));

        sender.Sent.Should().ContainSingle();
        var mail = sender.Sent[0];
        mail.To.Should().Be("ops@example.invalid");
        mail.Kind.Should().Be("operator-alert");
        mail.Subject.Should().Contain("[AZOA][CRITICAL]").And.Contain("circuit OPEN (test)");
        mail.Text.Should().Contain("commerce-breaker-open:test").And.Contain("stripe_auth_rejected");
        mail.Text.Should().NotContain("sk_").And.NotContain("whsec_").And.NotContain("Bearer");
        mail.Html.Should().NotContain("sk_").And.NotContain("whsec_").And.NotContain("Bearer");
    }

    [Fact]
    public async Task SendAsync_ThrottlesDuplicateKeysWithinCooldown_AndAllowsAfterExpiry()
    {
        var clock = new ManualClock(DateTimeOffset.Parse("2026-12-31T12:00:00Z"));
        var sender = new RecordingEmailSender();
        var sink = CreateSink(sender, operatorEmail: "ops@example.invalid", cooldownMinutes: 15, clock: clock);
        var alert = new OperatorAlert("dup-key", "critical", "Alert", "Details");

        await sink.SendAsync(alert);
        clock.Advance(TimeSpan.FromMinutes(10));
        await sink.SendAsync(alert);
        sender.Sent.Should().HaveCount(1);

        clock.Advance(TimeSpan.FromMinutes(6));
        await sink.SendAsync(alert);
        sender.Sent.Should().HaveCount(2);
    }

    [Fact]
    public async Task SendAsync_EvictsExpiredThenOldestWhenOverMaxTrackedKeys()
    {
        var clock = new ManualClock(DateTimeOffset.Parse("2026-12-31T12:00:00Z"));
        var sender = new RecordingEmailSender();
        var sink = CreateSink(sender, operatorEmail: "ops@example.invalid", cooldownMinutes: 15, clock: clock);

        // Fill to MaxTrackedKeys with distinct keys (each 1 second apart).
        for (var i = 0; i < EmailOperatorAlertSink.MaxTrackedKeys; i++)
        {
            await sink.SendAsync(new OperatorAlert($"key-{i}", "warning", "T", "S"));
            clock.Advance(TimeSpan.FromSeconds(1));
        }

        sender.Sent.Should().HaveCount(EmailOperatorAlertSink.MaxTrackedKeys);

        // Inserting one more key forces eviction of the oldest entry ("key-0") even though none are expired.
        await sink.SendAsync(new OperatorAlert("key-overflow", "warning", "T", "S"));
        sender.Sent.Should().HaveCount(EmailOperatorAlertSink.MaxTrackedKeys + 1);

        // "key-1" is still within cooldown so it is throttled; check before re-inserting "key-0" (which would evict "key-1").
        await sink.SendAsync(new OperatorAlert("key-1", "warning", "T", "S"));
        sender.Sent.Should().HaveCount(EmailOperatorAlertSink.MaxTrackedKeys + 1);

        // "key-0" was evicted so it sends again immediately.
        await sink.SendAsync(new OperatorAlert("key-0", "warning", "T", "S"));
        sender.Sent.Should().HaveCount(EmailOperatorAlertSink.MaxTrackedKeys + 2);
    }

    [Fact]
    public async Task SendAsync_SwallowsTransportExceptionsWithoutThrowing()
    {
        var sender = new RecordingEmailSender { ThrowOnSend = new HttpRequestException("simulated outage") };
        var sink = CreateSink(sender, operatorEmail: "ops@example.invalid");

        var act = () => sink.SendAsync(new OperatorAlert("net-fail", "critical", "Outage", "Details"));

        await act.Should().NotThrowAsync();
    }

    private static EmailOperatorAlertSink CreateSink(
        IOutboundEmailSender sender,
        string? operatorEmail,
        int? cooldownMinutes = null,
        TimeProvider? clock = null)
    {
        var data = new Dictionary<string, string?>();
        if (operatorEmail is not null)
            data[EmailOperatorAlertSink.OperatorEmailConfigKey] = operatorEmail;
        if (cooldownMinutes is not null)
            data[EmailOperatorAlertSink.CooldownMinutesConfigKey] = cooldownMinutes.Value.ToString();

        var config = new ConfigurationBuilder().AddInMemoryCollection(data).Build();
        return new EmailOperatorAlertSink(
            sender,
            config,
            clock ?? new ManualClock(DateTimeOffset.Parse("2026-12-31T12:00:00Z")),
            NullLogger<EmailOperatorAlertSink>.Instance);
    }

    private sealed class RecordingEmailSender : IOutboundEmailSender
    {
        public List<OutboundEmail> Sent { get; } = [];
        public Exception? ThrowOnSend { get; init; }

        public string Prepare(MemberHandoffDelivery message) => throw new NotSupportedException();
        public MemberHandoffDelivery Read(string protectedMessage) => throw new NotSupportedException();
        public bool SendsMail => true;
        public string ProviderName => "test";

        public Task<EmailDispatchResult> SendAsync(OutboundEmail email, CancellationToken ct)
        {
            if (ThrowOnSend is not null)
                throw ThrowOnSend;
            Sent.Add(email);
            return Task.FromResult(new EmailDispatchResult(EmailDispatchStatus.Sent, ProviderName, "msg_1", null, 1));
        }
    }

    private sealed class ManualClock(DateTimeOffset now) : TimeProvider
    {
        private DateTimeOffset _now = now;
        public override DateTimeOffset GetUtcNow() => _now;
        public void Advance(TimeSpan delta) => _now = _now.Add(delta);
    }
}
