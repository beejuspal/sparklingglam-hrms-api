ALTER TABLE attendance.AttendanceSessions ADD CONSTRAINT UQ_AttendanceSession_CorrectionEmployee UNIQUE(OrganizationId,Id,EmployeeId);
ALTER TABLE people.ApprovalAssignments ADD CONSTRAINT UQ_ApprovalAssignment_CorrectionEmployee UNIQUE(OrganizationId,Id,EmployeeId);
CREATE TABLE attendance.CorrectionRequests (
 Id uniqueidentifier NOT NULL PRIMARY KEY, OrganizationId uniqueidentifier NOT NULL, EmployeeId uniqueidentifier NOT NULL,
 WorkingDate date NOT NULL, SessionId uniqueidentifier NULL, Type varchar(32) NOT NULL,
 IssueKey varchar(100) NOT NULL, RequestedInUtc datetime2(7) NOT NULL, RequestedOutUtc datetime2(7) NULL,
 Reason nvarchar(2000) NOT NULL, Status varchar(32) NOT NULL, IsOpen bit NOT NULL,
 AssignedApproverUserId uniqueidentifier NOT NULL, ApproverAssignmentId uniqueidentifier NULL, IsDelegated bit NOT NULL DEFAULT 0,
 OriginalRecordId uniqueidentifier NULL, OriginalRecordVersion binary(8) NULL, OriginalSessionVersion binary(8) NULL,
 OriginalValuesJson nvarchar(max) NOT NULL CHECK(ISJSON(OriginalValuesJson)=1),
 AppliedSessionId uniqueidentifier NULL, Revision int NOT NULL DEFAULT 1 CHECK(Revision>0),
 DecisionAtUtc datetime2(7) NULL, DecisionByUserId uniqueidentifier NULL, Remarks nvarchar(2000) NULL, FinalActionVersion binary(8) NULL,
 CreatedAtUtc datetime2(7) NOT NULL DEFAULT SYSUTCDATETIME(), UpdatedAtUtc datetime2(7) NOT NULL DEFAULT SYSUTCDATETIME(), Version rowversion NOT NULL,
 UNIQUE(OrganizationId,Id), UNIQUE(OrganizationId,Id,EmployeeId),
 CHECK(Type IN ('MissingCheckIn','MissingCheckOut','MissingFullDay','IncorrectCheckIn','IncorrectCheckOut','TechnicalIssue','Other')),
 CHECK(Status IN ('Pending','MoreInformationRequired','Approved','Rejected','Cancelled')),
 CHECK((IsOpen=1 AND Status IN ('Pending','MoreInformationRequired')) OR (IsOpen=0 AND Status IN ('Approved','Rejected','Cancelled'))),
 CHECK(RequestedOutUtc IS NULL OR RequestedOutUtc>RequestedInUtc),
 FOREIGN KEY(OrganizationId,EmployeeId) REFERENCES people.Employees(OrganizationId,Id),
 FOREIGN KEY(OrganizationId,SessionId,EmployeeId) REFERENCES attendance.AttendanceSessions(OrganizationId,Id,EmployeeId),
 FOREIGN KEY(OrganizationId,OriginalRecordId,EmployeeId) REFERENCES attendance.AttendanceRecords(OrganizationId,Id,EmployeeId),
 FOREIGN KEY(OrganizationId,AppliedSessionId,EmployeeId) REFERENCES attendance.AttendanceSessions(OrganizationId,Id,EmployeeId),
 FOREIGN KEY(OrganizationId,AssignedApproverUserId) REFERENCES auth.Users(OrganizationId,Id),
 FOREIGN KEY(OrganizationId,ApproverAssignmentId,EmployeeId) REFERENCES people.ApprovalAssignments(OrganizationId,Id,EmployeeId),
 FOREIGN KEY(OrganizationId,DecisionByUserId) REFERENCES auth.Users(OrganizationId,Id)
);
CREATE UNIQUE INDEX UQ_CorrectionRequests_OpenIssue ON attendance.CorrectionRequests(OrganizationId,EmployeeId,WorkingDate,IssueKey) WHERE IsOpen=1;
CREATE INDEX IX_CorrectionRequests_Inbox ON attendance.CorrectionRequests(OrganizationId,AssignedApproverUserId,Status,CreatedAtUtc) INCLUDE(EmployeeId,WorkingDate);
CREATE INDEX IX_CorrectionRequests_Own ON attendance.CorrectionRequests(OrganizationId,EmployeeId,CreatedAtUtc) INCLUDE(Status,WorkingDate);
CREATE TABLE attendance.CorrectionHistory (
 Id uniqueidentifier NOT NULL PRIMARY KEY, OrganizationId uniqueidentifier NOT NULL, RequestId uniqueidentifier NOT NULL,
 ActorUserId uniqueidentifier NOT NULL, Action varchar(40) NOT NULL, Remarks nvarchar(2000) NULL,
 OriginalValuesJson nvarchar(max) NULL CHECK(OriginalValuesJson IS NULL OR ISJSON(OriginalValuesJson)=1),
 NewValuesJson nvarchar(max) NULL CHECK(NewValuesJson IS NULL OR ISJSON(NewValuesJson)=1),
 CreatedAtUtc datetime2(7) NOT NULL DEFAULT SYSUTCDATETIME(),
 FOREIGN KEY(OrganizationId,RequestId) REFERENCES attendance.CorrectionRequests(OrganizationId,Id),
 FOREIGN KEY(OrganizationId,ActorUserId) REFERENCES auth.Users(OrganizationId,Id)
);
CREATE INDEX IX_CorrectionHistory_Request ON attendance.CorrectionHistory(OrganizationId,RequestId,CreatedAtUtc);
CREATE UNIQUE INDEX UQ_CorrectionHistory_Approval ON attendance.CorrectionHistory(OrganizationId,RequestId,Action) WHERE Action='Approved';
ALTER TABLE attendance.AttendanceSessions ADD CONSTRAINT FK_AttendanceSessions_ApprovedCorrection
 FOREIGN KEY(OrganizationId,ApprovedSourceRequestId,EmployeeId) REFERENCES attendance.CorrectionRequests(OrganizationId,Id,EmployeeId);
CREATE UNIQUE INDEX UQ_AttendanceSessions_ApprovedCorrection ON attendance.AttendanceSessions(OrganizationId,ApprovedSourceRequestId) WHERE ApprovedSourceRequestId IS NOT NULL;

INSERT auth.Permissions(Id,Code,Description) VALUES(NEWID(),'attendance.correction.manage','Manage attendance correction inbox and audited approver delegation');
DECLARE @Changed TABLE(OrganizationId uniqueidentifier,RoleId uniqueidentifier);
INSERT auth.RolePermissions(OrganizationId,RoleId,PermissionId)
OUTPUT inserted.OrganizationId,inserted.RoleId INTO @Changed
SELECT r.OrganizationId,r.Id,p.Id FROM auth.Roles r CROSS JOIN auth.Permissions p
WHERE ((r.Code IN ('SuperAdmin','AdminHR') AND p.Code IN ('attendance.correction.approve','attendance.correction.manage'))
 OR (r.Code='Employee' AND p.Code='attendance.correction.create'))
AND NOT EXISTS(SELECT 1 FROM auth.RolePermissions rp WHERE rp.OrganizationId=r.OrganizationId AND rp.RoleId=r.Id AND rp.PermissionId=p.Id);
UPDATE u SET SecurityVersion=SecurityVersion+1,UpdatedAtUtc=SYSUTCDATETIME() FROM auth.Users u
WHERE EXISTS(SELECT 1 FROM auth.UserRoles ur JOIN @Changed c ON c.OrganizationId=ur.OrganizationId AND c.RoleId=ur.RoleId WHERE ur.OrganizationId=u.OrganizationId AND ur.UserId=u.Id);
UPDATE s SET RevokedAtUtc=SYSUTCDATETIME(),RevocationReason='correction_role_permissions' FROM auth.UserSessions s JOIN auth.Users u ON u.OrganizationId=s.OrganizationId AND u.Id=s.UserId
WHERE s.RevokedAtUtc IS NULL AND s.SecurityVersion<>u.SecurityVersion;
UPDATE t SET Status='Revoked',RevokedAtUtc=SYSUTCDATETIME() FROM auth.RefreshTokens t JOIN auth.UserSessions s ON s.OrganizationId=t.OrganizationId AND s.Id=t.UserSessionId
WHERE t.Status='Active' AND s.RevokedAtUtc IS NOT NULL;
