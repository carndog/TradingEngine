namespace TradingEngine.Application.Notifications;

public sealed record EmailOperationRejected(string ProviderStatus, string? ErrorKind = null);
