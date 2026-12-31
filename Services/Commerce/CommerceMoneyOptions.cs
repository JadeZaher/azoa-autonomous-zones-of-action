// SPDX-License-Identifier: UNLICENSED

namespace AZOA.WebAPI.Services.Commerce;

/// <summary>
/// Options for the commerce money engine, bound to section <c>"Commerce"</c>.
/// Credentials live strictly behind the credential seam and are never bound here.
/// </summary>
public sealed class CommerceMoneyOptions
{
    public const string SectionName = "Commerce";

    /// <summary>
    /// Reserved platform liability ceiling for the other rail in minor units (USD cents).
    /// Unset (<c>null</c>) or negative refuses every payout send (I6 fail-closed).
    /// </summary>
    public long? UnitLiabilityCeilingMinor { get; set; }

    /// <summary>Default statement descriptor prefix for hosted checkout sessions.</summary>
    public string? StatementDescriptorPrefix { get; set; } = "ESCHERBRID";

    /// <summary>Default number of days to hold earnings after delivery before release.</summary>
    public int DefaultHoldDaysAfterDelivery { get; set; }

    /// <summary>Per-sub-product HMAC secrets for outbound partner webhook callbacks. Never logged.</summary>
    public Dictionary<string, string> PartnerWebhookSecrets { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>When true, payout runs require a valid HMAC-SHA256 step-up approval header (opt-in; default false).</summary>
    public bool RequirePayoutStepUpApproval { get; set; }

    /// <summary>HMAC-SHA256 secret used to verify <c>X-Azoa-Payout-Approval</c> step-up headers. Never logged.</summary>
    public string? PayoutStepUpSecret { get; set; }
}
