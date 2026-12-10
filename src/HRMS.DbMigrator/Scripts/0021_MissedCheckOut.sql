-- A self-service session that is not checked out by the working day's end time plus a grace
-- period is closed as a missed check-out: the day counts as absent until an approved
-- attendance correction sets the check-out (to the day's end time). Existing rows are kept;
-- the API marks stale open sessions the next time it reads or writes that employee's attendance.
ALTER TABLE attendance.AttendanceSessions ADD MissedCheckOutAtUtc datetime2(7) NULL;
GO
ALTER TABLE attendance.AttendanceSessions WITH CHECK ADD CONSTRAINT CK_AttendanceSessions_MissedCheckOut
CHECK(MissedCheckOutAtUtc IS NULL OR CheckOutAtUtc IS NULL);

-- A missed session no longer blocks the employee's next check-in.
DROP INDEX UQ_AttendanceSession_Open ON attendance.AttendanceSessions;
CREATE UNIQUE INDEX UQ_AttendanceSession_Open ON attendance.AttendanceSessions(OrganizationId,EmployeeId)
WHERE CheckOutAtUtc IS NULL AND MissedCheckOutAtUtc IS NULL;

-- 0005 used a SQL Server generated CHECK name; discover only its Completeness constraint.
DECLARE @constraint sysname;
SELECT @constraint=name FROM sys.check_constraints
WHERE parent_object_id=OBJECT_ID(N'attendance.AttendanceRecords')
  AND CHARINDEX(N'[Completeness]',definition)>0;
IF @constraint IS NULL THROW 51000, 'Attendance completeness constraint was not found.', 1;
DECLARE @sql nvarchar(max)=N'ALTER TABLE attendance.AttendanceRecords DROP CONSTRAINT '+QUOTENAME(@constraint);
EXEC sys.sp_executesql @sql;
ALTER TABLE attendance.AttendanceRecords WITH CHECK ADD CONSTRAINT CK_AttendanceRecords_Completeness
CHECK(Completeness IN ('Open','Complete','MissedCheckOut'));
