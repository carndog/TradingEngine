namespace TradingEngine.Application.Notifications;

public sealed record EmailAmbiguous(string ErrorKind, string? ProviderOperationId = null);
