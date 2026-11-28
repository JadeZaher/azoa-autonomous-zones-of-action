namespace AZOA.WebAPI.Core;

/// <summary>
/// Human roles inside a tenant (identity-tenancy §13). No role implies another: <c>owner</c> is not <c>finance_approver</c>,
/// so a one-person tenant holds both explicitly. <c>member</c> is implied by an active membership and carries no money authority.
/// </summary>
public static class TenantRoles
{
    public const string Owner = "owner";
    public const string FinanceApprover = "finance_approver";
    public const string Member = "member";

    public static readonly IReadOnlyList<string> All = [Owner, FinanceApprover, Member];

    public static bool IsKnown(string? role) => role is not null && All.Contains(role, StringComparer.Ordinal);
}
