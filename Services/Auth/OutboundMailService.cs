using AZOA.WebAPI.Models;
using AZOA.WebAPI.Persistence.SurrealDb.Models;
using AZOA.WebAPI.Providers.Stores.Surreal;

namespace AZOA.WebAPI.Services.Auth;

/// <summary>
/// Hands a message to the configured provider and keeps the audit copy in <c>email_outbox</c> (protected, redacted body,
/// masked recipient, provider id and status). With the stub provider it does nothing. Never throws for a delivery failure.
/// </summary>
public sealed class OutboundMailService(IOutboundEmailSender sender, SurrealEmailOutboxStore outbox, TimeProvider clock,
    ILogger<OutboundMailService> logger)
{
    public bool SendsMail => sender.SendsMail;

    public async Task<EmailDispatchResult> SendAsync(OutboundEmail email, MemberHandoffDelivery redacted, CancellationToken ct)
    {
        if (!sender.SendsMail) return new EmailDispatchResult(EmailDispatchStatus.NotSent, sender.ProviderName);
        var now = clock.GetUtcNow();
        var rowId = email.Id.ToString("N");
        try
        {
            await outbox.CreateAsync(new EmailOutbox
            {
                Id = rowId, Kind = email.Kind, ToMasked = EmailOptions.Mask(email.To), Subject = email.Subject,
                ProtectedMessage = sender.Prepare(redacted), Provider = sender.ProviderName,
                Status = EmailOutbox.StatusQueued, CreatedAt = now, UpdatedAt = now,
            }, ct);
            var result = await sender.SendAsync(email, ct);
            await outbox.CompleteAsync(rowId, result.Status == EmailDispatchStatus.Sent ? EmailOutbox.StatusSent : EmailOutbox.StatusFailed,
                result.ProviderMessageId, result.ErrorCode, result.Attempts, clock.GetUtcNow(), ct);
            return result;
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            logger.LogError(exception, "Mail {Kind} {MessageId} to {Recipient} was not dispatched.", email.Kind, email.Id, EmailOptions.Mask(email.To));
            return new EmailDispatchResult(EmailDispatchStatus.Failed, sender.ProviderName, null, "internal");
        }
    }
}
