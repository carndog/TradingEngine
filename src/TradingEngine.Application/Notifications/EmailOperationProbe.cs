namespace TradingEngine.Application.Notifications;

public union EmailOperationProbe(
    EmailOperationUnknown,
    EmailOperationInFlight,
    EmailOperationSucceeded,
    EmailOperationRejected,
    EmailProbeFailed);
