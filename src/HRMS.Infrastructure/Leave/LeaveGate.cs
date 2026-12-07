using System.Data.Common;
using Dapper;
using Microsoft.Data.SqlClient;

namespace HRMS.Infrastructure.Leave;

/// <summary>
/// Serializes leave writes for one employee (overlap and balance checks), so different employees never wait on each other.
/// Take it after the shared scheduling gate, in the same transaction.
/// </summary>
public static class LeaveGate
{
    public static async Task LockEmployeeAsync(SqlConnection c, DbTransaction tx, Guid organization, Guid employee, CancellationToken ct)
    {
        var result = await c.ExecuteScalarAsync<int>(new CommandDefinition("DECLARE @r int; EXEC @r=sys.sp_getapplock @Resource=@Resource,@LockMode='Exclusive',@LockOwner='Transaction',@LockTimeout=10000; SELECT @r;",
            new { Resource = $"leave:{organization:N}:{employee:N}" }, tx, commandTimeout: 15, cancellationToken: ct));
        if (result < 0) throw new TimeoutException("The leave concurrency gate is unavailable.");
    }
}
