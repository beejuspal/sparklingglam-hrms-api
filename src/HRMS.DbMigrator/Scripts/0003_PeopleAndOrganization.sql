CREATE SCHEMA people;
GO
CREATE TABLE people.Departments (
 Id uniqueidentifier NOT NULL PRIMARY KEY, OrganizationId uniqueidentifier NOT NULL REFERENCES org.Organizations(Id),
 Code varchar(40) NOT NULL, Name nvarchar(150) NOT NULL, ParentDepartmentId uniqueidentifier NULL, IsActive bit NOT NULL,
 CreatedAtUtc datetime2(7) NOT NULL DEFAULT SYSUTCDATETIME(), UpdatedAtUtc datetime2(7) NOT NULL DEFAULT SYSUTCDATETIME(), Version rowversion NOT NULL,
 UNIQUE(OrganizationId,Id), UNIQUE(OrganizationId,Code),
 FOREIGN KEY(OrganizationId,ParentDepartmentId) REFERENCES people.Departments(OrganizationId,Id), CHECK(ParentDepartmentId <> Id)
);
CREATE TABLE people.Designations (
 Id uniqueidentifier NOT NULL PRIMARY KEY, OrganizationId uniqueidentifier NOT NULL REFERENCES org.Organizations(Id), Code varchar(40) NOT NULL, Name nvarchar(150) NOT NULL, IsActive bit NOT NULL,
 CreatedAtUtc datetime2(7) NOT NULL DEFAULT SYSUTCDATETIME(), UpdatedAtUtc datetime2(7) NOT NULL DEFAULT SYSUTCDATETIME(), Version rowversion NOT NULL,
 UNIQUE(OrganizationId,Id), UNIQUE(OrganizationId,Code)
);
CREATE TABLE people.WorkLocations (
 Id uniqueidentifier NOT NULL PRIMARY KEY, OrganizationId uniqueidentifier NOT NULL REFERENCES org.Organizations(Id), Code varchar(40) NOT NULL, Name nvarchar(150) NOT NULL, Address nvarchar(500) NULL, IsActive bit NOT NULL,
 CreatedAtUtc datetime2(7) NOT NULL DEFAULT SYSUTCDATETIME(), UpdatedAtUtc datetime2(7) NOT NULL DEFAULT SYSUTCDATETIME(), Version rowversion NOT NULL,
 UNIQUE(OrganizationId,Id), UNIQUE(OrganizationId,Code)
);
CREATE TABLE people.Employees (
 Id uniqueidentifier NOT NULL PRIMARY KEY, OrganizationId uniqueidentifier NOT NULL REFERENCES org.Organizations(Id), UserId uniqueidentifier NULL,
 EmployeeCode varchar(40) NOT NULL, FirstName nvarchar(100) NOT NULL, LastName nvarchar(100) NOT NULL, WorkEmail nvarchar(320) NOT NULL, Phone nvarchar(40) NULL,
 JoiningDate date NOT NULL, LeavingDate date NULL, Status varchar(24) NOT NULL CHECK(Status IN ('Active','Inactive','Resigned')),
 EmergencyContactJson nvarchar(1000) NULL CHECK(EmergencyContactJson IS NULL OR ISJSON(EmergencyContactJson)=1), PhotoFileObjectId uniqueidentifier NULL,
 CreatedAtUtc datetime2(7) NOT NULL DEFAULT SYSUTCDATETIME(), UpdatedAtUtc datetime2(7) NOT NULL DEFAULT SYSUTCDATETIME(), Version rowversion NOT NULL,
 UNIQUE(OrganizationId,Id), UNIQUE(OrganizationId,EmployeeCode),
 FOREIGN KEY(OrganizationId,UserId) REFERENCES auth.Users(OrganizationId,Id), CHECK(LeavingDate IS NULL OR LeavingDate >= JoiningDate)
);
CREATE UNIQUE INDEX UQ_Employees_User ON people.Employees(OrganizationId,UserId) WHERE UserId IS NOT NULL;
CREATE INDEX IX_Employees_Search ON people.Employees(OrganizationId,Status,EmployeeCode) INCLUDE(FirstName,LastName,WorkEmail,JoiningDate,LeavingDate,UserId);
ALTER TABLE auth.Users ADD CONSTRAINT FK_Users_Employee FOREIGN KEY(OrganizationId,EmployeeId) REFERENCES people.Employees(OrganizationId,Id);
CREATE TABLE people.EmployeeEmploymentHistory (
 Id uniqueidentifier NOT NULL PRIMARY KEY, OrganizationId uniqueidentifier NOT NULL, EmployeeId uniqueidentifier NOT NULL,
 DepartmentId uniqueidentifier NOT NULL, DesignationId uniqueidentifier NOT NULL, WorkLocationId uniqueidentifier NOT NULL, EmploymentType varchar(40) NOT NULL,
 EffectiveFrom date NOT NULL, EffectiveTo date NULL, CreatedAtUtc datetime2(7) NOT NULL DEFAULT SYSUTCDATETIME(), CreatedByUserId uniqueidentifier NOT NULL,
 UNIQUE(OrganizationId,Id), UNIQUE(OrganizationId,EmployeeId,EffectiveFrom), CHECK(EffectiveTo IS NULL OR EffectiveTo > EffectiveFrom),
 FOREIGN KEY(OrganizationId,EmployeeId) REFERENCES people.Employees(OrganizationId,Id),
 FOREIGN KEY(OrganizationId,DepartmentId) REFERENCES people.Departments(OrganizationId,Id),
 FOREIGN KEY(OrganizationId,DesignationId) REFERENCES people.Designations(OrganizationId,Id),
 FOREIGN KEY(OrganizationId,WorkLocationId) REFERENCES people.WorkLocations(OrganizationId,Id),
 FOREIGN KEY(OrganizationId,CreatedByUserId) REFERENCES auth.Users(OrganizationId,Id)
);
CREATE TABLE people.EmployeeManagerAssignments (
 Id uniqueidentifier NOT NULL PRIMARY KEY, OrganizationId uniqueidentifier NOT NULL, EmployeeId uniqueidentifier NOT NULL, ManagerEmployeeId uniqueidentifier NOT NULL,
 EffectiveFrom date NOT NULL, EffectiveTo date NULL, CreatedAtUtc datetime2(7) NOT NULL DEFAULT SYSUTCDATETIME(), CreatedByUserId uniqueidentifier NOT NULL,
 UNIQUE(OrganizationId,Id), UNIQUE(OrganizationId,EmployeeId,EffectiveFrom), CHECK(EffectiveTo IS NULL OR EffectiveTo > EffectiveFrom), CHECK(EmployeeId <> ManagerEmployeeId),
 FOREIGN KEY(OrganizationId,EmployeeId) REFERENCES people.Employees(OrganizationId,Id),
 FOREIGN KEY(OrganizationId,ManagerEmployeeId) REFERENCES people.Employees(OrganizationId,Id),
 FOREIGN KEY(OrganizationId,CreatedByUserId) REFERENCES auth.Users(OrganizationId,Id)
);
CREATE INDEX IX_ManagerAssignments_Team ON people.EmployeeManagerAssignments(OrganizationId,ManagerEmployeeId,EffectiveFrom,EffectiveTo) INCLUDE(EmployeeId);
CREATE TABLE people.ApprovalAssignments (
 Id uniqueidentifier NOT NULL PRIMARY KEY, OrganizationId uniqueidentifier NOT NULL, EmployeeId uniqueidentifier NOT NULL, ApproverUserId uniqueidentifier NOT NULL,
 RequestKind varchar(40) NOT NULL CHECK(RequestKind IN ('AttendanceCorrection','Leave')), EffectiveFrom date NOT NULL, EffectiveTo date NULL,
 CreatedAtUtc datetime2(7) NOT NULL DEFAULT SYSUTCDATETIME(), CreatedByUserId uniqueidentifier NOT NULL,
 UNIQUE(OrganizationId,Id), UNIQUE(OrganizationId,EmployeeId,RequestKind,EffectiveFrom), CHECK(EffectiveTo IS NULL OR EffectiveTo > EffectiveFrom),
 FOREIGN KEY(OrganizationId,EmployeeId) REFERENCES people.Employees(OrganizationId,Id),
 FOREIGN KEY(OrganizationId,ApproverUserId) REFERENCES auth.Users(OrganizationId,Id), FOREIGN KEY(OrganizationId,CreatedByUserId) REFERENCES auth.Users(OrganizationId,Id)
);
CREATE TABLE people.ChangeAuditLogs (
 Id uniqueidentifier NOT NULL PRIMARY KEY, OrganizationId uniqueidentifier NOT NULL REFERENCES org.Organizations(Id), ActorUserId uniqueidentifier NOT NULL,
 EntityId uniqueidentifier NOT NULL, Action varchar(60) NOT NULL, CreatedAtUtc datetime2(7) NOT NULL DEFAULT SYSUTCDATETIME(),
 FOREIGN KEY(OrganizationId,ActorUserId) REFERENCES auth.Users(OrganizationId,Id)
);
CREATE INDEX IX_PeopleAudit_Entity ON people.ChangeAuditLogs(OrganizationId,EntityId,CreatedAtUtc);
INSERT INTO auth.Permissions(Id,Code,Description) VALUES(NEWID(),'employees.read.own','Read own employee profile'),(NEWID(),'employees.read.team','Read direct reports');
-- Deliberate system-role expansion for this phase only. No financial permission is granted.
DECLARE @Changed TABLE(OrganizationId uniqueidentifier,RoleId uniqueidentifier);
INSERT INTO auth.RolePermissions(OrganizationId,RoleId,PermissionId)
OUTPUT inserted.OrganizationId,inserted.RoleId INTO @Changed
SELECT r.OrganizationId,r.Id,p.Id FROM auth.Roles r CROSS JOIN auth.Permissions p
WHERE ((r.Code IN ('SuperAdmin','AdminHR') AND p.Code IN ('employees.read','employees.create','employees.update'))
 OR (r.Code='Employee' AND p.Code='employees.read.own') OR (r.Code='Manager' AND p.Code IN ('employees.read.own','employees.read.team','leave.request.approve','attendance.correction.approve')))
AND NOT EXISTS(SELECT 1 FROM auth.RolePermissions rp WHERE rp.OrganizationId=r.OrganizationId AND rp.RoleId=r.Id AND rp.PermissionId=p.Id);
UPDATE u SET SecurityVersion=SecurityVersion+1,UpdatedAtUtc=SYSUTCDATETIME() FROM auth.Users u
WHERE EXISTS(SELECT 1 FROM auth.UserRoles ur JOIN @Changed c ON c.OrganizationId=ur.OrganizationId AND c.RoleId=ur.RoleId WHERE ur.OrganizationId=u.OrganizationId AND ur.UserId=u.Id);
UPDATE s SET RevokedAtUtc=SYSUTCDATETIME(),RevocationReason='phase4_role_permissions' FROM auth.UserSessions s JOIN auth.Users u ON u.OrganizationId=s.OrganizationId AND u.Id=s.UserId
WHERE s.RevokedAtUtc IS NULL AND s.SecurityVersion<>u.SecurityVersion;
UPDATE t SET Status='Revoked',RevokedAtUtc=SYSUTCDATETIME() FROM auth.RefreshTokens t JOIN auth.UserSessions s ON s.OrganizationId=t.OrganizationId AND s.Id=t.UserSessionId
WHERE t.Status='Active' AND s.RevokedAtUtc IS NOT NULL;
