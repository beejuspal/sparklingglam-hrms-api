using System.Data;
using Dapper;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Configuration;

namespace HRMS.Infrastructure.Database;

public sealed class SqlConnectionFactory(IConfiguration configuration)
{
    static SqlConnectionFactory()
    {
        // Match our datetime2 schema instead of provider-inferred SQL datetime rounding.
        SqlMapper.AddTypeMap(typeof(DateTime), DbType.DateTime2);
    }
    public bool IsConfigured => !string.IsNullOrWhiteSpace(configuration.GetConnectionString("Hrms"));

    public async Task<SqlConnection> OpenAsync(CancellationToken cancellationToken)
    {
        var value = configuration.GetConnectionString("Hrms");
        if (string.IsNullOrWhiteSpace(value))
        {
            throw new InvalidOperationException("Database connection is not configured.");
        }

        var connection = new SqlConnection(value);
        try
        {
            await connection.OpenAsync(cancellationToken);
            return connection;
        }
        catch
        {
            await connection.DisposeAsync();
            throw;
        }
    }
}
