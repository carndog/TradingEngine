using Azure;
using Azure.Communication.Email;
using TradingEngine.Application.Notifications;
using TradingEngine.Application.Ports;
using EmailSendResult = TradingEngine.Application.Notifications.EmailSendResult;

namespace TradingEngine.Infrastructure.Notifications;

public sealed class AcsEmailSender : IEmailSender
{
    private readonly EmailClient _client;
    private readonly EmailNotificationOptions _options;

    public AcsEmailSender(EmailNotificationOptions options)
        : this(new EmailClient(options.ConnectionString), options)
    {
    }

    internal AcsEmailSender(EmailClient client, EmailNotificationOptions options)
    {
        _client = client ?? throw new ArgumentNullException(nameof(client));
        _options = options ?? throw new ArgumentNullException(nameof(options));
    }

    public async Task<EmailSendResult> SendAsync(
        RecommendationEmail email,
        Guid operationId,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(email);

        EmailMessage message = new(
            _options.SenderAddress,
            new EmailRecipients(
                (email.RecipientAddresses ?? _options.RecipientAddresses)
                    .Select(address => new EmailAddress(address))
                    .ToList()),
            new EmailContent(email.Subject)
            {
                PlainText = email.PlainTextBody,
                Html = email.HtmlBody
            });

        try
        {
            EmailSendOperation operation = await _client.SendAsync(
                WaitUntil.Started,
                message,
                operationId,
                cancellationToken);

            return new EmailAccepted(operation.Id);
        }
        catch (OperationCanceledException) when (
            cancellationToken.IsCancellationRequested is false)
        {
            return new EmailAmbiguous("timeout");
        }
        catch (RequestFailedException exception)
        {
            return Classify(exception);
        }
        catch (Exception)
        {
            return new EmailAmbiguous("unexpected");
        }
    }

    public async Task<EmailOperationProbe> GetOperationStatusAsync(
        string operationId,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(operationId);

        try
        {
            EmailSendOperation operation = new(operationId, _client);
            await operation.UpdateStatusAsync(cancellationToken);

            return MapStatus(operation);
        }
        catch (RequestFailedException exception) when (exception.Status == 404)
        {
            return new EmailOperationUnknown();
        }
        catch (RequestFailedException exception) when (
            exception.Status is >= 200 and < 300)
        {
            return new EmailOperationRejected(
                exception.ErrorCode ?? "Failed",
                "provider_rejected");
        }
        catch (OperationCanceledException) when (
            cancellationToken.IsCancellationRequested is false)
        {
            return new EmailProbeFailed("timeout");
        }
        catch (RequestFailedException exception)
        {
            return new EmailProbeFailed(ErrorKind(exception));
        }
        catch (Exception)
        {
            return new EmailProbeFailed("unexpected");
        }
    }

    private static EmailOperationProbe MapStatus(EmailSendOperation operation)
    {
        string providerStatus = operation.HasValue
            ? operation.Value.Status.ToString()
            : "Running";

        if (operation.HasCompleted is false)
        {
            return new EmailOperationInFlight(providerStatus);
        }

        if (operation.HasValue is false)
        {
            return new EmailProbeFailed(providerStatus, providerStatus);
        }

        EmailSendStatus status = operation.Value.Status;
        if (status == EmailSendStatus.Succeeded)
        {
            return new EmailOperationSucceeded(providerStatus);
        }

        if (status == EmailSendStatus.Failed || status == EmailSendStatus.Canceled)
        {
            return new EmailOperationRejected(providerStatus);
        }

        return new EmailOperationInFlight(providerStatus);
    }

    private static EmailSendResult Classify(RequestFailedException exception)
    {
        string errorKind = ErrorKind(exception);
        if (exception.Status == 0 || exception.Status >= 500)
        {
            return new EmailAmbiguous(errorKind);
        }

        if (exception.Status is 408 or 429)
        {
            return new EmailTransientFailure(errorKind);
        }

        return new EmailTerminalFailure(errorKind);
    }

    private static string ErrorKind(RequestFailedException exception)
    {
        return exception.Status == 0
            ? "transport"
            : $"http_{exception.Status}";
    }
}
