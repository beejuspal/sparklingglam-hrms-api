using System.Data.Common;
using Dapper;
using Microsoft.Data.SqlClient;

namespace HRMS.Infrastructure.Attendance;

public static class AttendanceGate
{
    public static async Task LockAsync(SqlConnection connection, DbTransaction transaction, Guid organization, Guid employee, CancellationToken ct)
    {
        var result = await connection.ExecuteScalarAsync<int>(new CommandDefinition("""
            DECLARE @Result int;
            EXEC @Result=sys.sp_getapplock @Resource=@Resource,@LockMode='Exclusive',@LockOwner='Transaction',@LockTimeout=10000;
            SELECT @Result;
            """, new { Resource = $"attendance:{organization:N}:{employee:N}" }, transaction, commandTimeout: 15, cancellationToken: ct));
        if (result < 0) throw new TimeoutException("The attendance concurrency gate is unavailable.");
    }
}
