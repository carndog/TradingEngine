namespace TradingEngine.Application.Notifications;

public union EmailSendResult(
    EmailAccepted,
    EmailTransientFailure,
    EmailTerminalFailure,
    EmailAmbiguous);
