using AZOA.WebAPI.Providers.Stores.Surreal;
using FluentAssertions;

namespace AZOA.WebAPI.Tests.Auth;

/// <summary>The throttle retries only lost races; any other statement error must surface instead of becoming a lockout.</summary>
public sealed class ThrottleContentionClassifierTests
{
    [Theory]
    [InlineData("Cannot COMMIT: Transaction conflict: Transaction write conflict. This transaction can be retried", true)]
    [InlineData("Transaction conflict: Resource busy. This transaction can be retried", true)]
    [InlineData("Database record `tenant_member_link_throttle:abc` already exists", true)]
    [InlineData("Found NONE for field `attempts`, but expected a int", false)]
    [InlineData("There was a problem with the database: Connection refused", false)]
    public void Only_lost_races_are_retried(string message, bool retried)
        => SurrealTenantMemberLinkStore.IsContentionLoss(message).Should().Be(retried);
}
