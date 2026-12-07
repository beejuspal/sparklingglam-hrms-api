CREATE SCHEMA attendance;
GO
CREATE TABLE attendance.AttendanceRecords (
 Id uniqueidentifier NOT NULL PRIMARY KEY, OrganizationId uniqueidentifier NOT NULL, EmployeeId uniqueidentifier NOT NULL,
 WorkingDate date NOT NULL, TimeZoneId varchar(100) NOT NULL,
 Classification varchar(32) NOT NULL DEFAULT 'Unclassified' CHECK(Classification='Unclassified'),
 Completeness varchar(16) NOT NULL CHECK(Completeness IN ('Open','Complete')),
 CreatedAtUtc datetime2(7) NOT NULL DEFAULT SYSUTCDATETIME(), UpdatedAtUtc datetime2(7) NOT NULL DEFAULT SYSUTCDATETIME(), Version rowversion NOT NULL,
 UNIQUE(OrganizationId,Id), UNIQUE(OrganizationId,Id,EmployeeId), UNIQUE(OrganizationId,EmployeeId,WorkingDate),
 FOREIGN KEY(OrganizationId,EmployeeId) REFERENCES people.Employees(OrganizationId,Id)
);
CREATE INDEX IX_AttendanceRecords_Date ON attendance.AttendanceRecords(OrganizationId,WorkingDate,EmployeeId);
CREATE TABLE attendance.AttendanceSessions (
 Id uniqueidentifier NOT NULL PRIMARY KEY, OrganizationId uniqueidentifier NOT NULL, AttendanceRecordId uniqueidentifier NOT NULL, EmployeeId uniqueidentifier NOT NULL,
 CheckInAtUtc datetime2(7) NOT NULL, CheckOutAtUtc datetime2(7) NULL,
 Source varchar(40) NOT NULL CHECK(Source IN ('SelfService','Correction')), ApprovedSourceRequestId uniqueidentifier NULL,
 CreatedAtUtc datetime2(7) NOT NULL DEFAULT SYSUTCDATETIME(), Version rowversion NOT NULL,
 UNIQUE(OrganizationId,Id), CHECK(CheckOutAtUtc IS NULL OR CheckOutAtUtc>CheckInAtUtc),
 FOREIGN KEY(OrganizationId,AttendanceRecordId,EmployeeId) REFERENCES attendance.AttendanceRecords(OrganizationId,Id,EmployeeId)
);
CREATE UNIQUE INDEX UQ_AttendanceSession_Open ON attendance.AttendanceSessions(OrganizationId,EmployeeId) WHERE CheckOutAtUtc IS NULL;
CREATE INDEX IX_AttendanceSessions_Record ON attendance.AttendanceSessions(OrganizationId,AttendanceRecordId,CheckInAtUtc);
CREATE TABLE attendance.AttendanceBreaks (
 Id uniqueidentifier NOT NULL PRIMARY KEY, OrganizationId uniqueidentifier NOT NULL, AttendanceSessionId uniqueidentifier NOT NULL,
 StartAtUtc datetime2(7) NOT NULL, EndAtUtc datetime2(7) NULL,
 CreatedAtUtc datetime2(7) NOT NULL DEFAULT SYSUTCDATETIME(), Version rowversion NOT NULL,
 UNIQUE(OrganizationId,Id), CHECK(EndAtUtc IS NULL OR EndAtUtc>=StartAtUtc),
 FOREIGN KEY(OrganizationId,AttendanceSessionId) REFERENCES attendance.AttendanceSessions(OrganizationId,Id)
);
CREATE UNIQUE INDEX UQ_AttendanceBreak_Open ON attendance.AttendanceBreaks(OrganizationId,AttendanceSessionId) WHERE EndAtUtc IS NULL;
CREATE INDEX IX_AttendanceBreaks_Session ON attendance.AttendanceBreaks(OrganizationId,AttendanceSessionId,StartAtUtc);
CREATE TABLE attendance.AttendanceAuditLogs (
 Id uniqueidentifier NOT NULL PRIMARY KEY, OrganizationId uniqueidentifier NOT NULL, EmployeeId uniqueidentifier NOT NULL,
 AttendanceRecordId uniqueidentifier NOT NULL, ActorUserId uniqueidentifier NOT NULL, Action varchar(50) NOT NULL,
 CreatedAtUtc datetime2(7) NOT NULL DEFAULT SYSUTCDATETIME(),
 FOREIGN KEY(OrganizationId,AttendanceRecordId,EmployeeId) REFERENCES attendance.AttendanceRecords(OrganizationId,Id,EmployeeId),
 FOREIGN KEY(OrganizationId,ActorUserId) REFERENCES auth.Users(OrganizationId,Id)
);
CREATE INDEX IX_AttendanceAudit_Record ON attendance.AttendanceAuditLogs(OrganizationId,AttendanceRecordId,CreatedAtUtc);
CREATE TABLE attendance.OperationResults (
 OrganizationId uniqueidentifier NOT NULL, UserId uniqueidentifier NOT NULL, IdempotencyKey uniqueidentifier NOT NULL,
 Operation varchar(40) NOT NULL, ResponseJson nvarchar(max) NOT NULL CHECK(ISJSON(ResponseJson)=1),
 CreatedAtUtc datetime2(7) NOT NULL DEFAULT SYSUTCDATETIME(), PRIMARY KEY(OrganizationId,UserId,IdempotencyKey),
 FOREIGN KEY(OrganizationId,UserId) REFERENCES auth.Users(OrganizationId,Id)
);
INSERT auth.Permissions(Id,Code,Description) VALUES(NEWID(),'attendance.write.own','Record own attendance sessions and breaks');
DECLARE @Changed TABLE(OrganizationId uniqueidentifier,RoleId uniqueidentifier);
INSERT auth.RolePermissions(OrganizationId,RoleId,PermissionId)
OUTPUT inserted.OrganizationId,inserted.RoleId INTO @Changed
SELECT r.OrganizationId,r.Id,p.Id FROM auth.Roles r CROSS JOIN auth.Permissions p
WHERE ((r.Code='Employee' AND p.Code IN ('attendance.read.own','attendance.write.own'))
 OR(r.Code='Manager' AND p.Code IN ('attendance.read.own','attendance.read.team'))
 OR(r.Code IN ('SuperAdmin','AdminHR') AND p.Code IN ('attendance.read.own','attendance.read.all')))
AND NOT EXISTS(SELECT 1 FROM auth.RolePermissions rp WHERE rp.OrganizationId=r.OrganizationId AND rp.RoleId=r.Id AND rp.PermissionId=p.Id);
UPDATE u SET SecurityVersion=SecurityVersion+1,UpdatedAtUtc=SYSUTCDATETIME() FROM auth.Users u
WHERE EXISTS(SELECT 1 FROM auth.UserRoles ur JOIN @Changed c ON c.OrganizationId=ur.OrganizationId AND c.RoleId=ur.RoleId WHERE ur.OrganizationId=u.OrganizationId AND ur.UserId=u.Id);
UPDATE s SET RevokedAtUtc=SYSUTCDATETIME(),RevocationReason='basic_attendance_permissions' FROM auth.UserSessions s JOIN auth.Users u ON u.OrganizationId=s.OrganizationId AND u.Id=s.UserId
WHERE s.RevokedAtUtc IS NULL AND s.SecurityVersion<>u.SecurityVersion;
UPDATE t SET Status='Revoked',RevokedAtUtc=SYSUTCDATETIME() FROM auth.RefreshTokens t JOIN auth.UserSessions s ON s.OrganizationId=t.OrganizationId AND s.Id=t.UserSessionId
WHERE t.Status='Active' AND s.RevokedAtUtc IS NOT NULL;
