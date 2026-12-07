-- Forward-only simplified workflow. Preserve historical Phase 9 policy/accounting tables and data.
CREATE TABLE [leave].SimpleRequests (
 Id uniqueidentifier NOT NULL PRIMARY KEY,OrganizationId uniqueidentifier NOT NULL,EmployeeId uniqueidentifier NOT NULL,
 StartDate date NOT NULL,EndDate date NOT NULL,DayPart varchar(4) NOT NULL CHECK(DayPart IN ('Full','AM','PM')),
 RequestedDays decimal(9,4) NOT NULL CHECK(RequestedDays>0),WorkingDays decimal(9,4) NULL,
 Reason nvarchar(2000) NOT NULL,Status varchar(16) NOT NULL CHECK(Status IN ('Pending','Approved','Rejected','Cancelled')),
 AssignedApproverUserId uniqueidentifier NULL,AttachmentId uniqueidentifier NULL,WarningsJson nvarchar(2000) NOT NULL CHECK(ISJSON(WarningsJson)=1),
 IdempotencyKey uniqueidentifier NOT NULL,PayloadHash varchar(64) NOT NULL,
 DecisionAtUtc datetime2(7) NULL,DecisionByUserId uniqueidentifier NULL,Remarks nvarchar(2000) NULL,
 FinalActionVersion binary(8) NULL,LastAction varchar(20) NULL,
 CreatedAtUtc datetime2(7) NOT NULL DEFAULT SYSUTCDATETIME(),UpdatedAtUtc datetime2(7) NOT NULL DEFAULT SYSUTCDATETIME(),Version rowversion NOT NULL,
 UNIQUE(OrganizationId,Id),UNIQUE(OrganizationId,Id,EmployeeId),UNIQUE(OrganizationId,EmployeeId,IdempotencyKey),
 CHECK(EndDate>=StartDate),CHECK(WorkingDays IS NULL OR (WorkingDays>=0 AND WorkingDays<=RequestedDays)),
 FOREIGN KEY(OrganizationId,EmployeeId) REFERENCES people.Employees(OrganizationId,Id),
 FOREIGN KEY(OrganizationId,AssignedApproverUserId) REFERENCES auth.Users(OrganizationId,Id),
 FOREIGN KEY(OrganizationId,DecisionByUserId) REFERENCES auth.Users(OrganizationId,Id),
 FOREIGN KEY(OrganizationId,AttachmentId,EmployeeId) REFERENCES [leave].EvidenceFiles(OrganizationId,Id,OwnerEmployeeId)
);
CREATE INDEX IX_SimpleLeave_Employee ON [leave].SimpleRequests(OrganizationId,EmployeeId,CreatedAtUtc) INCLUDE(Status,StartDate,EndDate);
CREATE INDEX IX_SimpleLeave_Status ON [leave].SimpleRequests(OrganizationId,Status,CreatedAtUtc) INCLUDE(EmployeeId,StartDate,EndDate);
CREATE TABLE [leave].SimpleRequestDays (
 Id uniqueidentifier NOT NULL PRIMARY KEY,OrganizationId uniqueidentifier NOT NULL,RequestId uniqueidentifier NOT NULL,EmployeeId uniqueidentifier NOT NULL,BusinessDate date NOT NULL,
 DayPart varchar(4) NOT NULL CHECK(DayPart IN ('Full','AM','PM')),RequestedUnits decimal(9,4) NOT NULL CHECK(RequestedUnits IN (0.5,1)),
 WorkingUnits decimal(9,4) NULL,CalendarKind varchar(24) NOT NULL,CalendarSnapshotJson nvarchar(max) NOT NULL CHECK(ISJSON(CalendarSnapshotJson)=1),IsBlocking bit NOT NULL,
 UNIQUE(OrganizationId,RequestId,BusinessDate),CHECK(WorkingUnits IS NULL OR (WorkingUnits IN (0,0.5,1) AND WorkingUnits<=RequestedUnits)),
 FOREIGN KEY(OrganizationId,RequestId,EmployeeId) REFERENCES [leave].SimpleRequests(OrganizationId,Id,EmployeeId)
);
CREATE INDEX IX_SimpleLeaveDays_Overlap ON [leave].SimpleRequestDays(OrganizationId,EmployeeId,BusinessDate,IsBlocking) INCLUDE(DayPart,RequestId);
CREATE TABLE [leave].SimpleHistory (
 Id uniqueidentifier NOT NULL PRIMARY KEY,OrganizationId uniqueidentifier NOT NULL,RequestId uniqueidentifier NOT NULL,ActorUserId uniqueidentifier NOT NULL,
 Action varchar(40) NOT NULL,Remarks nvarchar(2000) NULL,CreatedAtUtc datetime2(7) NOT NULL DEFAULT SYSUTCDATETIME(),
 FOREIGN KEY(OrganizationId,RequestId) REFERENCES [leave].SimpleRequests(OrganizationId,Id),FOREIGN KEY(OrganizationId,ActorUserId) REFERENCES auth.Users(OrganizationId,Id)
);
CREATE INDEX IX_SimpleLeaveHistory_Request ON [leave].SimpleHistory(OrganizationId,RequestId,CreatedAtUtc);

DECLARE @Changed TABLE(OrganizationId uniqueidentifier,RoleId uniqueidentifier);
DELETE rp OUTPUT deleted.OrganizationId,deleted.RoleId INTO @Changed
FROM auth.RolePermissions rp JOIN auth.Permissions p ON p.Id=rp.PermissionId
WHERE p.Code IN ('leave.manage','leave.balance.manage');
INSERT auth.RolePermissions(OrganizationId,RoleId,PermissionId)
OUTPUT inserted.OrganizationId,inserted.RoleId INTO @Changed
SELECT r.OrganizationId,r.Id,p.Id FROM auth.Roles r CROSS JOIN auth.Permissions p
WHERE ((r.Code IN ('SuperAdmin','AdminHR') AND p.Code IN ('leave.read.all','leave.request.manage','leave.request.approve'))
 OR(r.Code IN ('Employee','Manager') AND p.Code IN ('leave.read.own','leave.request.create'))
 OR(r.Code='Manager' AND p.Code IN ('leave.read.team','leave.request.approve')))
AND NOT EXISTS(SELECT 1 FROM auth.RolePermissions rp WHERE rp.OrganizationId=r.OrganizationId AND rp.RoleId=r.Id AND rp.PermissionId=p.Id);
UPDATE u SET SecurityVersion=SecurityVersion+1,UpdatedAtUtc=SYSUTCDATETIME() FROM auth.Users u
WHERE EXISTS(SELECT 1 FROM auth.UserRoles ur JOIN @Changed c ON c.OrganizationId=ur.OrganizationId AND c.RoleId=ur.RoleId WHERE ur.OrganizationId=u.OrganizationId AND ur.UserId=u.Id);
UPDATE s SET RevokedAtUtc=SYSUTCDATETIME(),RevocationReason='simple_leave_permissions' FROM auth.UserSessions s
JOIN auth.Users u ON u.OrganizationId=s.OrganizationId AND u.Id=s.UserId WHERE s.RevokedAtUtc IS NULL AND s.SecurityVersion<>u.SecurityVersion;
UPDATE t SET Status='Revoked',RevokedAtUtc=SYSUTCDATETIME() FROM auth.RefreshTokens t JOIN auth.UserSessions s
ON s.OrganizationId=t.OrganizationId AND s.Id=t.UserSessionId WHERE t.Status='Active' AND s.RevokedAtUtc IS NOT NULL;
