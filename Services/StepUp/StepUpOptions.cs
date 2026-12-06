// SPDX-License-Identifier: UNLICENSED

namespace AZOA.WebAPI.Services.StepUp;

/// <summary>Bound from the <c>StepUp</c> section; see Services/StepUp/AGENTS.md. TimeSpans use the d.hh:mm:ss grammar.</summary>
public sealed class StepUpOptions
{
    public const string SectionName = "StepUp";

    /// <summary><c>Enforce</c> (default, fail closed) or <c>Off</c>.</summary>
    public string Mode { get; set; } = "Enforce";

    /// <summary>Action kinds AZOA's own money routes require approval for.</summary>
    public List<string> RequiredActions { get; set; } = [];

    public TimeSpan ApprovalTtl { get; set; } = TimeSpan.FromMinutes(2);

    public TimeSpan RemovalDelay { get; set; } = TimeSpan.FromHours(72);

    /// <summary>A device added to an existing account cannot approve Device-tier workflow steps until this has passed (F6).</summary>
    public TimeSpan NewDeviceApprovalDelay { get; set; } = TimeSpan.FromHours(24);

    /// <summary>A device enrolled within this window of the account being created (onboarding) is exempt from the delay.</summary>
    public TimeSpan OnboardingWindow { get; set; } = TimeSpan.FromMinutes(30);

    public TimeSpan EnrolmentTokenTtl { get; set; } = TimeSpan.FromMinutes(10);

    /// <summary>Maximum age of <c>auth_time</c> for an enrolment-token request.</summary>
    public TimeSpan FreshLoginWindow { get; set; } = TimeSpan.FromMinutes(5);

    /// <summary>Algorithms every device must enrol and sign with.</summary>
    public List<string> RequiredAlgorithms { get; set; } = [StepUpAlgorithms.Es256, StepUpAlgorithms.MlDsa65];

    public bool Enforcing => !string.Equals(Mode, "Off", StringComparison.OrdinalIgnoreCase);

    /// <summary>Approval lifetime clamped to 60-600 s.</summary>
    public TimeSpan ClampedApprovalTtl => TimeSpan.FromSeconds(Math.Clamp(ApprovalTtl.TotalSeconds, 60, 600));
}

/// <summary>Suite names exactly as the authenticator protocol spells them.</summary>
public static class StepUpAlgorithms
{
    public const string Es256 = "ES256";
    public const string MlDsa65 = "ML-DSA-65";
}
