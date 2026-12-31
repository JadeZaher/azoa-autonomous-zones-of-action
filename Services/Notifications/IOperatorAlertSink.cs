// SPDX-License-Identifier: UNLICENSED

namespace AZOA.WebAPI.Services.Notifications;

/// <summary>
/// A structured operational alert intended for node operators.
/// Callers must include only stable identifiers, severities, and reason codes — never secrets, tokens, or PII.
/// </summary>
public sealed record OperatorAlert(string Key, string Severity, string Title, string Summary);

/// <summary>Best-effort sink for operational alerts raised by runtime safeguards.</summary>
public interface IOperatorAlertSink
{
    /// <summary>Delivers an operator alert without throwing on delivery failures or unconfigured channels.</summary>
    Task SendAsync(OperatorAlert alert, CancellationToken ct = default);
}
