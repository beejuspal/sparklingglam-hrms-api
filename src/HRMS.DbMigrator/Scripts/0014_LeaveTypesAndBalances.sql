-- 1. Remove the unused Phase 9 leave-accounting tables (0010) and their outbox (0011), but only when all of them are empty.
--    [leave].Types is reused below and [leave].EvidenceFiles is still used by simple leave requests.
IF NOT EXISTS(SELECT 1 FROM [leave].Ledger) AND NOT EXISTS(SELECT 1 FROM [leave].RequestAllocations) AND NOT EXISTS(SELECT 1 FROM [leave].RequestDays)
 AND NOT EXISTS(SELECT 1 FROM [leave].Balances) AND NOT EXISTS(SELECT 1 FROM [leave].Assignments) AND NOT EXISTS(SELECT 1 FROM [leave].Policies)
 AND NOT EXISTS(SELECT 1 FROM [leave].PeriodLocks) AND NOT EXISTS(SELECT 1 FROM notify.LeaveEmailOutbox)
BEGIN
 DROP TABLE notify.LeaveEmailOutbox;
 DROP TABLE [leave].Ledger;
 DROP TABLE [leave].RequestAllocations;
 DROP TABLE [leave].RequestDays;
 DROP TABLE [leave].Balances;
 DROP TABLE [leave].Assignments;
 DROP TABLE [leave].Policies;
 DROP TABLE [leave].PeriodLocks;
END
ELSE PRINT 'Phase 9 leave-accounting tables hold data and were kept.';
-- The old request/history tables go too when both are empty (History can hold leave-type audit rows from Phase 9).
IF NOT EXISTS(SELECT 1 FROM [leave].History) AND NOT EXISTS(SELECT 1 FROM [leave].Requests)
 AND OBJECT_ID('notify.LeaveEmailOutbox') IS NULL AND OBJECT_ID('[leave].RequestDays') IS NULL
BEGIN
 DROP TABLE [leave].History;
 DROP TABLE [leave].Requests;
END
ELSE PRINT 'Phase 9 leave request/history tables were kept.';
GO

-- 2. Leave types: Casual, Sick and Bereavement only. YearlyDays is the HR-editable entitlement for every BS fiscal year.
--    ExceedPolicy 'Block' refuses a request beyond the balance; 'Warn' allows it with a warning (Bereavement).
ALTER TABLE [leave].Types ADD
 YearlyDays decimal(9,4) NOT NULL CONSTRAINT DF_LeaveTypes_YearlyDays DEFAULT 12 CONSTRAINT CK_LeaveTypes_YearlyDays CHECK(YearlyDays BETWEEN 0 AND 366),
 ExceedPolicy varchar(8) NOT NULL CONSTRAINT DF_LeaveTypes_ExceedPolicy DEFAULT 'Block' CONSTRAINT CK_LeaveTypes_ExceedPolicy CHECK(ExceedPolicy IN ('Block','Warn'));
GO
UPDATE [leave].Types SET IsActive=0 WHERE Code NOT IN ('CL','SL','BL');
UPDATE t SET Name=v.Name,IsActive=1,YearlyDays=12,ExceedPolicy=v.Policy
FROM [leave].Types t JOIN (VALUES('CL',N'Casual Leave','Block'),('SL',N'Sick Leave','Block'),('BL',N'Bereavement Leave','Warn')) v(Code,Name,Policy) ON v.Code=t.Code;
INSERT [leave].Types(Id,OrganizationId,Code,Name,IsActive,YearlyDays,ExceedPolicy)
SELECT NEWID(),o.Id,v.Code,v.Name,1,12,v.Policy FROM org.Organizations o
CROSS JOIN (VALUES('CL',N'Casual Leave','Block'),('SL',N'Sick Leave','Block'),('BL',N'Bereavement Leave','Warn')) v(Code,Name,Policy)
WHERE NOT EXISTS(SELECT 1 FROM [leave].Types t WHERE t.OrganizationId=o.Id AND t.Code=v.Code);

-- 3. Requests carry a type. Requests made before this change keep a NULL type and count against no balance.
ALTER TABLE [leave].SimpleRequests ADD LeaveTypeId uniqueidentifier NULL;
GO
ALTER TABLE [leave].SimpleRequests ADD CONSTRAINT FK_SimpleRequests_LeaveType FOREIGN KEY(OrganizationId,LeaveTypeId) REFERENCES [leave].Types(OrganizationId,Id);
CREATE INDEX IX_SimpleLeave_EmployeeType ON [leave].SimpleRequests(OrganizationId,EmployeeId,LeaveTypeId,Status);

-- 4. HR edits leave types and entitlements with leave.manage (removed in 0012, restored here).
DECLARE @Changed TABLE(OrganizationId uniqueidentifier,RoleId uniqueidentifier);
INSERT auth.RolePermissions(OrganizationId,RoleId,PermissionId)
OUTPUT inserted.OrganizationId,inserted.RoleId INTO @Changed
SELECT r.OrganizationId,r.Id,p.Id FROM auth.Roles r CROSS JOIN auth.Permissions p
WHERE r.Code IN ('SuperAdmin','AdminHR') AND p.Code='leave.manage'
AND NOT EXISTS(SELECT 1 FROM auth.RolePermissions rp WHERE rp.OrganizationId=r.OrganizationId AND rp.RoleId=r.Id AND rp.PermissionId=p.Id);
UPDATE u SET SecurityVersion=SecurityVersion+1,UpdatedAtUtc=SYSUTCDATETIME() FROM auth.Users u
WHERE EXISTS(SELECT 1 FROM auth.UserRoles ur JOIN @Changed c ON c.OrganizationId=ur.OrganizationId AND c.RoleId=ur.RoleId WHERE ur.OrganizationId=u.OrganizationId AND ur.UserId=u.Id);
UPDATE s SET RevokedAtUtc=SYSUTCDATETIME(),RevocationReason='leave_type_permissions' FROM auth.UserSessions s
JOIN auth.Users u ON u.OrganizationId=s.OrganizationId AND u.Id=s.UserId WHERE s.RevokedAtUtc IS NULL AND s.SecurityVersion<>u.SecurityVersion;
UPDATE t SET Status='Revoked',RevokedAtUtc=SYSUTCDATETIME() FROM auth.RefreshTokens t JOIN auth.UserSessions s
ON s.OrganizationId=t.OrganizationId AND s.Id=t.UserSessionId WHERE t.Status='Active' AND s.RevokedAtUtc IS NOT NULL;
