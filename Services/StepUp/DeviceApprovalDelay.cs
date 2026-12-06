using AZOA.WebAPI.Interfaces.Stores;
using AZOA.WebAPI.Models.StepUp;
using Microsoft.Extensions.Options;

namespace AZOA.WebAPI.Services.StepUp;

/// <summary>
/// The new-device approval delay (security review F6c): a device added to an existing account approves Device-tier steps only after
/// <c>StepUp:NewDeviceApprovalDelay</c>; one enrolled within <c>StepUp:OnboardingWindow</c> of the member creating the account is exempt.
/// Shared by the approval gate (to refuse) and the device list (to say when it can approve). See Services/Actions/Approvals/AGENTS.md §hardening.
/// </summary>
public sealed class DeviceApprovalDelay(IUserStore users, IOptions<StepUpOptions> options, TimeProvider clock, SurrealForge.Client.Query.ISurrealExecutor executor)
{
    /// <summary>When the device may first approve, or null when it already can.</summary>
    public async Task<DateTimeOffset?> NotUsableUntilAsync(Guid userId, StepUpDevice device, CancellationToken ct)
    {
        if (await SelfRegisteredAtAsync(userId, ct) is { } created && device.EnrolledAt - created <= options.Value.OnboardingWindow) return null;
        var usableAt = device.EnrolledAt + options.Value.NewDeviceApprovalDelay;
        return clock.GetUtcNow() >= usableAt ? null : usableAt;
    }

    /// <summary>
    /// When the member created this account themselves (first-party sign-up or invite acceptance), else null. An account created
    /// on someone's behalf (tenant-owned, a tenant's external subject, or the target of a member handoff) gets no onboarding
    /// exemption: its creator may have held the first session (security review R4c).
    /// </summary>
    private async Task<DateTimeOffset?> SelfRegisteredAtAsync(Guid userId, CancellationToken ct)
    {
        if ((await users.GetByIdAsync(userId, ct)).Result is not { OwnerTenantId: null, ExternalUserId: null } user) return null;
        string link = "user:" + userId.ToString("N"), bare = userId.ToString("N");
        var handedOff = await executor.QueryAsync<Persistence.SurrealDb.Models.MemberHandoff>(
            SurrealForge.Client.Query.SurrealQuery<Persistence.SurrealDb.Models.MemberHandoff>.From().Where(h => h.TargetUserId == link || h.TargetUserId == bare).Limit(1), ct);
        return handedOff.Count > 0 ? null : new DateTimeOffset(DateTime.SpecifyKind(user.CreatedDate, DateTimeKind.Utc));
    }
}
