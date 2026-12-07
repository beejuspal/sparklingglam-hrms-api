using System.Data.Common;
using Dapper;
using Microsoft.Data.SqlClient;

namespace HRMS.Infrastructure.Scheduling;

/// <summary>Take this organization gate before any employee attendance gate, inside the same transaction.</summary>
public static class SchedulingGate
{
    public static Task LockAsync(SqlConnection connection, DbTransaction transaction, Guid organization, CancellationToken ct) =>
        LockCoreAsync(connection, transaction, organization, "Exclusive", ct);

    public static Task LockReadAsync(SqlConnection connection, DbTransaction transaction, Guid organization, CancellationToken ct) =>
        LockCoreAsync(connection, transaction, organization, "Shared", ct);

    private static async Task LockCoreAsync(SqlConnection connection, DbTransaction transaction, Guid organization, string mode, CancellationToken ct)
    {
        var result = await connection.ExecuteScalarAsync<int>(new CommandDefinition("""
            DECLARE @Result int;
            EXEC @Result=sys.sp_getapplock @Resource=@Resource,@LockMode=@Mode,@LockOwner='Transaction',@LockTimeout=10000;
            SELECT @Result;
            """, new { Resource = $"scheduling:{organization:N}", Mode = mode }, transaction, commandTimeout: 15, cancellationToken: ct));
        if (result < 0) throw new TimeoutException("The scheduling concurrency gate is unavailable.");
    }
}
