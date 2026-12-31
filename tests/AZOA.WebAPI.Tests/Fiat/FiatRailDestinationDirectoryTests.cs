// SPDX-License-Identifier: UNLICENSED

using AZOA.WebAPI.Interfaces;
using AZOA.WebAPI.Interfaces.Managers;
using AZOA.WebAPI.Models.Requests;
using AZOA.WebAPI.Models.Responses;
using AZOA.WebAPI.Providers.Fiat;
using AZOA.WebAPI.Services.Actions;
using AZOA.WebAPI.Services.Fiat.OffRamp;
using FluentAssertions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Xunit;

namespace AZOA.WebAPI.Tests.Fiat;

public sealed class FiatRailDestinationDirectoryTests
{
    [Fact]
    public void RailId_matches_fiat_usd_rail()
    {
        var directory = new FiatRailDestinationDirectory(
            Mock.Of<IPayoutAccountService>(),
            NullLogger<FiatRailDestinationDirectory>.Instance);

        directory.RailId.Should().Be(FiatRailIds.UsdRail);
    }

    [Fact]
    public async Task Ready_payout_account_returns_true()
    {
        var userId = Guid.NewGuid();
        var payouts = new Mock<IPayoutAccountService>();
        payouts.Setup(p => p.RequireReadyAccountAsync(userId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(AZOAResult<string>.Success("acct_ready_123", "Success"));

        var directory = new FiatRailDestinationDirectory(payouts.Object, NullLogger<FiatRailDestinationDirectory>.Instance);

        (await directory.HasUsableDestinationAsync(userId)).Should().BeTrue();
    }

    [Theory]
    [InlineData(true, "acct_ignored")]
    [InlineData(false, "")]
    [InlineData(false, "   ")]
    public async Task Error_or_empty_account_returns_false(bool isError, string accountId)
    {
        var userId = Guid.NewGuid();
        var payouts = new Mock<IPayoutAccountService>();
        var response = isError
            ? AZOAResult<string>.Failure("Not ready")
            : AZOAResult<string>.Success(accountId, "Success");
        payouts.Setup(p => p.RequireReadyAccountAsync(userId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(response);

        var directory = new FiatRailDestinationDirectory(payouts.Object, NullLogger<FiatRailDestinationDirectory>.Instance);

        (await directory.HasUsableDestinationAsync(userId)).Should().BeFalse();
    }

    [Fact]
    public async Task Empty_user_id_fails_closed_without_calling_payout_service()
    {
        var payouts = new Mock<IPayoutAccountService>(MockBehavior.Strict);
        var directory = new FiatRailDestinationDirectory(payouts.Object, NullLogger<FiatRailDestinationDirectory>.Instance);

        (await directory.HasUsableDestinationAsync(Guid.Empty)).Should().BeFalse();
        payouts.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task Exception_fails_closed_and_logs_without_pii_or_secrets()
    {
        var userId = Guid.NewGuid();
        var payouts = new Mock<IPayoutAccountService>();
        payouts.Setup(p => p.RequireReadyAccountAsync(userId, It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("jane@example.test sk_test_SECRET123 acct_999"));

        var logger = new CapturingLogger();
        var directory = new FiatRailDestinationDirectory(payouts.Object, logger);

        (await directory.HasUsableDestinationAsync(userId)).Should().BeFalse();

        var line = logger.Lines.Should().ContainSingle().Which;
        line.Should().Contain(nameof(InvalidOperationException));
        line.Should().NotContain(userId.ToString("N"))
            .And.NotContain(userId.ToString("D"))
            .And.NotContain("jane@example.test")
            .And.NotContain("sk_test_SECRET123")
            .And.NotContain("acct_999");
    }

    [Fact]
    public async Task Value_rail_gate_uses_directory_only_for_fiat_usd_rail()
    {
        var userId = Guid.NewGuid();
        var payouts = new Mock<IPayoutAccountService>();
        payouts.Setup(p => p.RequireReadyAccountAsync(userId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(AZOAResult<string>.Success("acct_ready_123", "Success"));

        var wallets = new Mock<IWalletManager>();
        wallets.Setup(w => w.QueryAsync(It.IsAny<WalletQueryRequest>(), userId, null))
            .ReturnsAsync(AZOAResult<IEnumerable<IWallet>>.Success([], "Success"));

        var directory = new FiatRailDestinationDirectory(payouts.Object, NullLogger<FiatRailDestinationDirectory>.Instance);
        var gate = new ValueRailCapabilityGate(wallets.Object, destinationDirectories: [directory]);

        (await gate.HasUsableDestinationAsync(userId, FiatRailIds.UsdRail)).Should().BeTrue();
        (await gate.HasUsableDestinationAsync(userId, "Algorand")).Should().BeFalse();
        payouts.Verify(p => p.RequireReadyAccountAsync(userId, It.IsAny<CancellationToken>()), Times.Once);
    }

    private sealed class CapturingLogger : ILogger<FiatRailDestinationDirectory>
    {
        public List<string> Lines { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter)
            => Lines.Add(formatter(state, exception));
    }
}
