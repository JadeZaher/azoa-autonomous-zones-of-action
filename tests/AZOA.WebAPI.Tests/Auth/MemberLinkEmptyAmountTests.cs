using AZOA.WebAPI.Services.Auth;
using FluentAssertions;

namespace AZOA.WebAPI.Tests.Auth;

public sealed class MemberLinkEmptyAmountTests
{
    // Each provider's real zero format; the Algorand/Solana fixed-point forms are what broke linking live.
    [Theory]
    [InlineData("0", true)]
    [InlineData("0.000000", true)]
    [InlineData("0.000000000", true)]
    [InlineData("00", true)]
    [InlineData("0.100000", false)]
    [InlineData("12", false)]
    [InlineData("1e-9", false)]
    [InlineData("-0", false)]
    [InlineData("", false)]
    [InlineData(null, false)]
    [InlineData(".", false)]
    [InlineData("0.0.0", false)]
    public void Only_a_plainly_zero_amount_counts_as_empty(string? amount, bool empty)
        => MemberLinkService.IsZeroAmount(amount).Should().Be(empty);
}
