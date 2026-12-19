namespace TradingEngine.Application.Notifications;

public sealed record EmailProbeFailed(string ErrorKind, string? ProviderStatus = null);
