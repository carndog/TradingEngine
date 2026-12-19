using NodaTime;
using TradingEngine.Application.Ports;

namespace TradingEngine.Application.Notifications;

public sealed class EmailDeliveryDispatcher
{
    private readonly IEmailDeliveryStore _store;
    private readonly IEmailSender _sender;
    private readonly IClock _clock;
    private readonly int _claimLeaseSeconds;
    private readonly int _maxAttempts;

    public EmailDeliveryDispatcher(IEmailDeliveryStore store, IEmailSender sender, IClock clock,
        int claimLeaseSeconds, int maxAttempts)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(claimLeaseSeconds, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(maxAttempts, 1);
        _store = store ?? throw new ArgumentNullException(nameof(store));
        _sender = sender ?? throw new ArgumentNullException(nameof(sender));
        _clock = clock ?? throw new ArgumentNullException(nameof(clock));
        _claimLeaseSeconds = claimLeaseSeconds;
        _maxAttempts = maxAttempts;
    }

    public async Task<EmailDispatchResult> DispatchAsync(
        EmailDeliveryWork delivery,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(delivery);
        cancellationToken.ThrowIfCancellationRequested();
        Guid claimToken = Guid.CreateVersion7();
        Instant claimedAt = _clock.GetCurrentInstant();
        Instant claimedUntil = claimedAt.Plus(
            Duration.FromSeconds(_claimLeaseSeconds));

        NotificationClaim? claim = await _store.TryClaimAsync(
            delivery.Id,
            claimToken,
            claimedUntil,
            claimedAt,
            cancellationToken);
        if (claim is null)
        {
            return Item(delivery, DispatchItemOutcome.ClaimSkipped, null);
        }

        bool submissionPersisted = claim.Status != NotificationStatus.Pending
            || claim.ProviderOperationId is not null;
        if (submissionPersisted)
        {
            return await ProbeSubmissionAsync(
                delivery,
                claim,
                claimToken,
                cancellationToken);
        }

        return await SubmitAsync(delivery, claimToken, cancellationToken);
    }

    private async Task<EmailDispatchResult> ProbeSubmissionAsync(
        EmailDeliveryWork delivery,
        NotificationClaim claim,
        Guid claimToken,
        CancellationToken cancellationToken)
    {
        string operationId = claim.ProviderOperationId
            ?? delivery.Id.ToString("D");

        EmailOperationProbe probe = await _sender.GetOperationStatusAsync(
            operationId,
            cancellationToken);

        NotificationStatus unresolvedStatus = claim.Status == NotificationStatus.Submitted
            ? NotificationStatus.Submitted
            : NotificationStatus.Ambiguous;

        return probe switch
        {
            EmailOperationSucceeded succeeded => await RecordAndMapAsync(
                delivery,
                claimToken,
                NotificationStatus.Sent,
                NotificationAttemptOutcome.ResolvedSucceeded,
                null,
                operationId,
                succeeded.ProviderStatus,
                DispatchItemOutcome.Sent,
                cancellationToken),

            EmailOperationRejected rejected => await RecordAndMapAsync(
                delivery,
                claimToken,
                NotificationStatus.Failed,
                NotificationAttemptOutcome.ResolvedRejected,
                rejected.ErrorKind,
                operationId,
                rejected.ProviderStatus,
                DispatchItemOutcome.Failed,
                cancellationToken),

            EmailOperationUnknown => await RecordAndMapAsync(
                delivery,
                claimToken,
                unresolvedStatus,
                NotificationAttemptOutcome.Unresolved,
                "operation_unknown",
                operationId,
                null,
                DispatchItemOutcome.Ambiguous,
                cancellationToken),

            EmailOperationInFlight inFlight => await RecordAndMapAsync(
                delivery,
                claimToken,
                NotificationStatus.Submitted,
                NotificationAttemptOutcome.Unresolved,
                null,
                null,
                inFlight.ProviderStatus,
                DispatchItemOutcome.InFlight,
                cancellationToken),

            EmailProbeFailed failed => await RecordAndMapAsync(
                delivery,
                claimToken,
                unresolvedStatus,
                NotificationAttemptOutcome.Unresolved,
                failed.ErrorKind,
                null,
                failed.ProviderStatus,
                DispatchItemOutcome.Ambiguous,
                cancellationToken),

            null => await RecordAndMapAsync(
                delivery,
                claimToken,
                unresolvedStatus,
                NotificationAttemptOutcome.Unresolved,
                "invalid_probe_result",
                null,
                null,
                DispatchItemOutcome.Ambiguous,
                cancellationToken)
        };
    }

    private async Task<EmailDispatchResult> SubmitAsync(
        EmailDeliveryWork delivery,
        Guid claimToken,
        CancellationToken cancellationToken)
    {
        BeginSubmissionResult began = await _store.TryBeginSubmissionAsync(
            delivery.Id,
            claimToken,
            delivery.Id.ToString("D"),
            _maxAttempts,
            _clock.GetCurrentInstant(),
            cancellationToken);

        switch (began)
        {
            case BeginSubmissionResult.Began:
                return await SendAsync(delivery, claimToken, cancellationToken);

            case BeginSubmissionResult.AttemptsExhausted:
                return await RecordAndMapAsync(
                    delivery,
                    claimToken,
                    NotificationStatus.Failed,
                    NotificationAttemptOutcome.Suppressed,
                    "max_attempts_exceeded",
                    null,
                    null,
                    DispatchItemOutcome.Suppressed,
                    cancellationToken);

            default:
                return Item(delivery, DispatchItemOutcome.ClaimLost, null);
        }
    }

    private async Task<EmailDispatchResult> SendAsync(
        EmailDeliveryWork delivery,
        Guid claimToken,
        CancellationToken cancellationToken)
    {
        RecommendationEmail email = delivery.Render();

        EmailSendResult send;
        try
        {
            send = await _sender.SendAsync(
                email,
                delivery.Id,
                cancellationToken);
        }
        catch (OperationCanceledException) when (
            cancellationToken.IsCancellationRequested is false)
        {
            send = new EmailAmbiguous("timeout");
        }

        return send switch
        {
            EmailAccepted accepted => await RecordAndMapAsync(
                delivery,
                claimToken,
                NotificationStatus.Submitted,
                NotificationAttemptOutcome.Submitted,
                null,
                accepted.ProviderOperationId ?? delivery.Id.ToString("D"),
                null,
                DispatchItemOutcome.Submitted,
                cancellationToken),

            EmailTransientFailure transient => await RecordAndMapAsync(
                delivery,
                claimToken,
                NotificationStatus.Pending,
                NotificationAttemptOutcome.Failed,
                transient.ErrorKind,
                null,
                null,
                DispatchItemOutcome.RetryPending,
                cancellationToken),

            EmailTerminalFailure terminal => await RecordAndMapAsync(
                delivery,
                claimToken,
                NotificationStatus.Failed,
                NotificationAttemptOutcome.Failed,
                terminal.ErrorKind,
                null,
                null,
                DispatchItemOutcome.Failed,
                cancellationToken),

            EmailAmbiguous ambiguous => await RecordAndMapAsync(
                delivery,
                claimToken,
                NotificationStatus.Ambiguous,
                NotificationAttemptOutcome.Ambiguous,
                ambiguous.ErrorKind,
                ambiguous.ProviderOperationId ?? delivery.Id.ToString("D"),
                null,
                DispatchItemOutcome.Ambiguous,
                cancellationToken),

            null => await RecordAndMapAsync(
                delivery,
                claimToken,
                NotificationStatus.Ambiguous,
                NotificationAttemptOutcome.Ambiguous,
                "invalid_send_result",
                delivery.Id.ToString("D"),
                null,
                DispatchItemOutcome.Ambiguous,
                cancellationToken)
        };
    }

    private async Task<EmailDispatchResult> RecordAndMapAsync(
        EmailDeliveryWork delivery,
        Guid claimToken,
        NotificationStatus status,
        NotificationAttemptOutcome attemptOutcome,
        string? errorKind,
        string? providerOperationId,
        string? providerStatus,
        DispatchItemOutcome mapped,
        CancellationToken cancellationToken)
    {
        Instant attemptedAt = _clock.GetCurrentInstant();

        bool recorded = await _store.RecordOutcomeAsync(
            new EmailDeliveryOutcome(
                delivery.Id,
                claimToken,
                status,
                attemptOutcome,
                attemptedAt,
                attemptedAt,
                providerOperationId,
                providerStatus,
                errorKind),
            cancellationToken);

        return recorded
            ? Item(delivery, mapped, errorKind)
            : Item(delivery, DispatchItemOutcome.ClaimLost, errorKind);
    }

    private static EmailDispatchResult Item(EmailDeliveryWork delivery, DispatchItemOutcome outcome, string? errorKind)
    {
        return new EmailDispatchResult(delivery.Id, outcome, errorKind);
    }
}
