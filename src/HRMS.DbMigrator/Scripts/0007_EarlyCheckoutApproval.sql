-- Preserve all existing attendance, break history and correction requests.
-- 0006 used a SQL Server generated CHECK name; discover only its Type constraint.
DECLARE @constraint sysname;
SELECT @constraint=name FROM sys.check_constraints
WHERE parent_object_id=OBJECT_ID(N'attendance.CorrectionRequests')
  AND CHARINDEX(N'[Type]',definition)>0;
IF @constraint IS NULL THROW 51000, 'Correction request type constraint was not found.', 1;
DECLARE @sql nvarchar(max)=N'ALTER TABLE attendance.CorrectionRequests DROP CONSTRAINT '+QUOTENAME(@constraint);
EXEC sys.sp_executesql @sql;
ALTER TABLE attendance.CorrectionRequests WITH CHECK ADD CONSTRAINT CK_CorrectionRequests_Type
CHECK(Type IN ('MissingCheckIn','MissingCheckOut','MissingFullDay','IncorrectCheckIn','IncorrectCheckOut','TechnicalIssue','Other','EarlyCheckOut'));
