using System.Data;
using Microsoft.Data.SqlClient;
using NodaTime;

namespace TradingEngine.Infrastructure.Persistence;

public sealed class CollectionAttemptRetention(string connectionString)
{
    private static readonly string Sql = ReadSql();

    public static Instant Cutoff(Instant now) => now - Duration.FromDays(30);

    public async Task<(long Eligible, long Removed, long Remaining)> RunAsync(
        Instant now, int batchLimit, CancellationToken cancellationToken)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(batchLimit);
        SqlConnectionStringBuilder settings = new(connectionString) { Pooling = false };
        if (settings.ConnectTimeout is > 0 and < 120)
        {
            settings.ConnectTimeout = 120;
        }

        await using SqlConnection connection = new(settings.ConnectionString);
        try
        {
            await connection.OpenAsync(cancellationToken);
        }
        catch (SqlException error)
        {
            error.Data["RetentionStage"] = "connect";
            throw;
        }

        await using SqlCommand command = connection.CreateCommand();
        command.CommandText = Sql;
        command.CommandTimeout = 1800;
        command.Parameters.Add("@Cutoff", SqlDbType.DateTime2).Value = Cutoff(now).ToDateTimeUtc();
        command.Parameters.Add("@BatchLimit", SqlDbType.Int).Value = batchLimit;

        await using SqlDataReader reader = await command.ExecuteReaderAsync(cancellationToken);
        if (await reader.ReadAsync(cancellationToken) is false)
        {
            throw new InvalidOperationException("Missing attempt retention totals.");
        }

        return (reader.GetInt64(0), reader.GetInt64(1), reader.GetInt64(2));
    }

    private static string ReadSql()
    {
        Type type = typeof(CollectionAttemptRetention);
        using Stream stream = type.Assembly.GetManifestResourceStream(type, "RetainCollectionAttempts.sql")
            ?? throw new InvalidOperationException("Missing attempt retention SQL.");
        using StreamReader reader = new(stream);
        return reader.ReadToEnd();
    }
}
