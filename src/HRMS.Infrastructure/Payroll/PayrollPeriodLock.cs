using System.Data.Common;
using Dapper;
using Microsoft.Data.SqlClient;

namespace HRMS.Infrastructure.Payroll;

/// <summary>
/// An approved payroll run locks its dates. Writers that change pay inputs (leave approval, attendance correction approval)
/// take this gate shared and check for a lock; payroll approval takes it exclusive, so neither can slip past the other.
/// </summary>
public static class PayrollPeriodLock
{
    public static async Task<bool> IsLockedAsync(SqlConnection c, DbTransaction tx, Guid organization, DateTime from, DateTime to, CancellationToken ct)
    {
        await GateAsync(c, tx, organization, "Shared", ct);
        return await c.ExecuteScalarAsync<int>(new CommandDefinition(
            "SELECT COUNT(*) FROM payroll.Runs WHERE OrganizationId=@Org AND Status='Approved' AND FromDate<=@To AND ToDate>=@From;",
            new { Org = organization, From = from.Date, To = to.Date }, tx, commandTimeout: 15, cancellationToken: ct)) > 0;
    }

    public static Task LockForApprovalAsync(SqlConnection c, DbTransaction tx, Guid organization, CancellationToken ct) =>
        GateAsync(c, tx, organization, "Exclusive", ct);

    private static async Task GateAsync(SqlConnection c, DbTransaction tx, Guid organization, string mode, CancellationToken ct)
    {
        var result = await c.ExecuteScalarAsync<int>(new CommandDefinition("DECLARE @r int; EXEC @r=sys.sp_getapplock @Resource=@Resource,@LockMode=@Mode,@LockOwner='Transaction',@LockTimeout=10000; SELECT @r;",
            new { Resource = $"payroll:{organization:N}", Mode = mode }, tx, commandTimeout: 15, cancellationToken: ct));
        if (result < 0) throw new TimeoutException("The payroll period gate is unavailable.");
    }
}
