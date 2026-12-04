using Microsoft.Data.SqlClient;
using NodaTime;

namespace TradingEngine.Api.Diagnostics;

internal sealed class SqlLastCollectedPriceReader(string connectionString) : ILastCollectedPriceReader
{
    public async Task<Instant?> ReadAsync(CancellationToken cancellationToken)
    {
        SqlConnectionStringBuilder builder = new(connectionString) { ConnectTimeout = 5 };
        await using SqlConnection connection = new(builder.ConnectionString);
        await connection.OpenAsync(cancellationToken);
        await using SqlCommand command = new("SELECT MAX([RetrievedAt]) FROM [PriceObservations]", connection)
        {
            CommandTimeout = 5
        };
        object? result = await command.ExecuteScalarAsync(cancellationToken);
        return result is DateTime value
            ? Instant.FromDateTimeUtc(DateTime.SpecifyKind(value, DateTimeKind.Utc))
            : null;
    }
}
