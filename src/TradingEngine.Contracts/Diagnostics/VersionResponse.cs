namespace TradingEngine.Contracts.Diagnostics;

public sealed record VersionResponse(string Application, string Version, string Commit)
{
    public string DeploymentEnvironment { get; init; } = "Unknown";
}
