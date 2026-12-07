using Dapper;
using Microsoft.Data.SqlClient;

namespace HRMS.Infrastructure.Database;

public sealed class DatabaseReadiness(SqlConnectionFactory connections)
{
    public async Task<bool> CheckAsync(CancellationToken cancellationToken)
    {
        if (!connections.IsConfigured)
        {
            return false;
        }

        try
        {
            await using var connection = await connections.OpenAsync(cancellationToken);
            var command = new CommandDefinition("SELECT CAST(1 AS int);", commandTimeout: 3, cancellationToken: cancellationToken);
            return await connection.ExecuteScalarAsync<int>(command) == 1;
        }
        catch (Exception exception) when (exception is SqlException or ArgumentException or InvalidOperationException)
        {
            // Never return or log SQL exception text, which can include configuration.
            return false;
        }
    }
}
