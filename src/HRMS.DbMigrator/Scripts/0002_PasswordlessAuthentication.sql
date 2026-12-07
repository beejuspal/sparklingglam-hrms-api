CREATE SCHEMA auth;
GO
CREATE TABLE auth.Users
(
 Id uniqueidentifier NOT NULL PRIMARY KEY,
 OrganizationId uniqueidentifier NOT NULL REFERENCES org.Organizations(Id),
 Email nvarchar(320) NOT NULL, NormalizedEmail nvarchar(320) NOT NULL, DisplayName nvarchar(200) NOT NULL,
 EmployeeId uniqueidentifier NULL,
 AccountKind varchar(24) NOT NULL CHECK (AccountKind IN ('Employee','Administrator')),
 Status varchar(24) NOT NULL CHECK (Status IN ('Invited','Active','Inactive','Blocked')),
 IsEmploymentEligible bit NOT NULL DEFAULT 0,
 SecurityVersion bigint NOT NULL DEFAULT 1 CHECK (SecurityVersion > 0),
 LastAuthenticatedAtUtc datetime2(7) NULL,
 CreatedAtUtc datetime2(7) NOT NULL DEFAULT SYSUTCDATETIME(), UpdatedAtUtc datetime2(7) NOT NULL DEFAULT SYSUTCDATETIME(),
 Version rowversion NOT NULL,
 CONSTRAINT UQ_Users_OrganizationId_Id UNIQUE (OrganizationId,Id),
 CONSTRAINT UQ_Users_Email UNIQUE (OrganizationId,NormalizedEmail)
);
CREATE TABLE auth.Roles
(
 Id uniqueidentifier NOT NULL PRIMARY KEY, OrganizationId uniqueidentifier NOT NULL REFERENCES org.Organizations(Id),
 Code varchar(60) NOT NULL, Name nvarchar(100) NOT NULL, IsSystem bit NOT NULL DEFAULT 0,
 CreatedAtUtc datetime2(7) NOT NULL DEFAULT SYSUTCDATETIME(), Version rowversion NOT NULL,
 UNIQUE (OrganizationId,Id), UNIQUE (OrganizationId,Code)
);
CREATE TABLE auth.Permissions
(
 Id uniqueidentifier NOT NULL PRIMARY KEY, Code varchar(100) NOT NULL UNIQUE, Description nvarchar(300) NOT NULL,
 CreatedAtUtc datetime2(7) NOT NULL DEFAULT SYSUTCDATETIME()
);
CREATE TABLE auth.UserRoles
(
 OrganizationId uniqueidentifier NOT NULL, UserId uniqueidentifier NOT NULL, RoleId uniqueidentifier NOT NULL,
 CreatedAtUtc datetime2(7) NOT NULL DEFAULT SYSUTCDATETIME(),
 PRIMARY KEY (OrganizationId,UserId,RoleId),
 FOREIGN KEY (OrganizationId,UserId) REFERENCES auth.Users(OrganizationId,Id),
 FOREIGN KEY (OrganizationId,RoleId) REFERENCES auth.Roles(OrganizationId,Id)
);
CREATE INDEX IX_UserRoles_Role ON auth.UserRoles(OrganizationId,RoleId,UserId);
CREATE TABLE auth.RolePermissions
(
 OrganizationId uniqueidentifier NOT NULL, RoleId uniqueidentifier NOT NULL, PermissionId uniqueidentifier NOT NULL REFERENCES auth.Permissions(Id),
 CreatedAtUtc datetime2(7) NOT NULL DEFAULT SYSUTCDATETIME(),
 PRIMARY KEY (OrganizationId,RoleId,PermissionId),
 FOREIGN KEY (OrganizationId,RoleId) REFERENCES auth.Roles(OrganizationId,Id)
);
CREATE TABLE auth.LoginOtps
(
 Id uniqueidentifier NOT NULL PRIMARY KEY, OrganizationId uniqueidentifier NOT NULL REFERENCES org.Organizations(Id),
 UserId uniqueidentifier NULL, IdentityKey binary(32) NOT NULL, BrowserContextHash binary(32) NOT NULL,
 Purpose varchar(40) NOT NULL DEFAULT 'Login' CHECK (Purpose IN ('Login')),
 CodeHmac binary(32) NOT NULL, HmacKeyVersion varchar(40) NOT NULL,
 Status varchar(24) NOT NULL CHECK (Status IN ('Active','Consumed','Invalidated','Expired','Exhausted')),
 ExpiresAtUtc datetime2(7) NOT NULL, AttemptCount int NOT NULL DEFAULT 0,
 MaxAttempts int NOT NULL CHECK (MaxAttempts BETWEEN 1 AND 10),
 ConsumedAtUtc datetime2(7) NULL, InvalidatedAtUtc datetime2(7) NULL,
 CreatedAtUtc datetime2(7) NOT NULL DEFAULT SYSUTCDATETIME(), Version rowversion NOT NULL,
 UNIQUE (OrganizationId,Id),
 FOREIGN KEY (OrganizationId,UserId) REFERENCES auth.Users(OrganizationId,Id),
 CHECK (ExpiresAtUtc > CreatedAtUtc), CHECK (AttemptCount BETWEEN 0 AND MaxAttempts),
 CHECK (Status <> 'Consumed' OR ConsumedAtUtc IS NOT NULL)
);
CREATE UNIQUE INDEX UQ_LoginOtps_Active ON auth.LoginOtps(OrganizationId,IdentityKey,Purpose) WHERE Status='Active';
CREATE INDEX IX_LoginOtps_Expires ON auth.LoginOtps(ExpiresAtUtc,Status);
CREATE TABLE auth.AuthRateLimitEvents
(
 Id uniqueidentifier NOT NULL PRIMARY KEY, OrganizationId uniqueidentifier NOT NULL REFERENCES org.Organizations(Id),
 IdentityKey binary(32) NOT NULL, EventType varchar(16) NOT NULL CHECK (EventType IN ('Request','Verify')),
 OccurredAtUtc datetime2(7) NOT NULL
);
CREATE INDEX IX_AuthRateLimitEvents_Window ON auth.AuthRateLimitEvents(OrganizationId,IdentityKey,EventType,OccurredAtUtc);
CREATE TABLE auth.AuthEmailDispatches
(
 Id uniqueidentifier NOT NULL PRIMARY KEY, OrganizationId uniqueidentifier NOT NULL, LoginOtpId uniqueidentifier NOT NULL,
 EncryptedPayload varbinary(max) NULL, EncryptionKeyVersion varchar(80) NOT NULL,
 Status varchar(32) NOT NULL DEFAULT 'Pending' CHECK (Status IN ('Pending','Leased','Sent','Expired','Failed','Cancelled')),
 ExpiresAtUtc datetime2(7) NOT NULL, AttemptCount int NOT NULL DEFAULT 0 CHECK (AttemptCount>=0),
 NextAttemptAtUtc datetime2(7) NOT NULL, LeaseUntilUtc datetime2(7) NULL, LeaseOwner varchar(80) NULL,
 SentAtUtc datetime2(7) NULL, SafeFailureCode varchar(80) NULL,
 CreatedAtUtc datetime2(7) NOT NULL DEFAULT SYSUTCDATETIME(), Version rowversion NOT NULL,
 FOREIGN KEY (OrganizationId,LoginOtpId) REFERENCES auth.LoginOtps(OrganizationId,Id),
 UNIQUE (OrganizationId,LoginOtpId),
 CHECK (Status NOT IN ('Pending','Leased') OR EncryptedPayload IS NOT NULL)
);
CREATE INDEX IX_AuthEmailDispatches_Ready ON auth.AuthEmailDispatches(Status,NextAttemptAtUtc);
CREATE TABLE auth.UserSessions
(
 Id uniqueidentifier NOT NULL PRIMARY KEY, OrganizationId uniqueidentifier NOT NULL, UserId uniqueidentifier NOT NULL,
 FamilyId uniqueidentifier NOT NULL UNIQUE, SecurityVersion bigint NOT NULL,
 AuthMethod varchar(40) NOT NULL, AuthenticatedAtUtc datetime2(7) NOT NULL, LastActivityAtUtc datetime2(7) NOT NULL,
 IdleExpiresAtUtc datetime2(7) NOT NULL, AbsoluteExpiresAtUtc datetime2(7) NOT NULL,
 RevokedAtUtc datetime2(7) NULL, RevocationReason varchar(80) NULL, DeviceLabel nvarchar(200) NULL,
 CreatedAtUtc datetime2(7) NOT NULL DEFAULT SYSUTCDATETIME(), Version rowversion NOT NULL,
 UNIQUE (OrganizationId,Id), FOREIGN KEY (OrganizationId,UserId) REFERENCES auth.Users(OrganizationId,Id),
 CHECK (AbsoluteExpiresAtUtc > AuthenticatedAtUtc), CHECK (IdleExpiresAtUtc <= AbsoluteExpiresAtUtc)
);
CREATE INDEX IX_UserSessions_User ON auth.UserSessions(OrganizationId,UserId,RevokedAtUtc,AbsoluteExpiresAtUtc);
CREATE TABLE auth.RefreshTokens
(
 Id uniqueidentifier NOT NULL PRIMARY KEY, OrganizationId uniqueidentifier NOT NULL, UserSessionId uniqueidentifier NOT NULL,
 TokenHash binary(32) NOT NULL UNIQUE, Status varchar(24) NOT NULL CHECK (Status IN ('Active','Rotated','Revoked','Expired')),
 ExpiresAtUtc datetime2(7) NOT NULL, RotatedAtUtc datetime2(7) NULL, RevokedAtUtc datetime2(7) NULL,
 ReplacedByTokenId uniqueidentifier NULL, CreatedAtUtc datetime2(7) NOT NULL DEFAULT SYSUTCDATETIME(), Version rowversion NOT NULL,
 UNIQUE (OrganizationId,UserSessionId,Id),
 FOREIGN KEY (OrganizationId,UserSessionId) REFERENCES auth.UserSessions(OrganizationId,Id),
 FOREIGN KEY (OrganizationId,UserSessionId,ReplacedByTokenId) REFERENCES auth.RefreshTokens(OrganizationId,UserSessionId,Id),
 CHECK (ExpiresAtUtc > CreatedAtUtc), CHECK (Status <> 'Rotated' OR RotatedAtUtc IS NOT NULL)
);
CREATE UNIQUE INDEX UQ_RefreshTokens_Active ON auth.RefreshTokens(OrganizationId,UserSessionId) WHERE Status='Active';
CREATE INDEX IX_RefreshTokens_Session ON auth.RefreshTokens(OrganizationId,UserSessionId,ExpiresAtUtc);
CREATE TABLE auth.AuthenticationAuditLogs
(
 Id uniqueidentifier NOT NULL PRIMARY KEY, OrganizationId uniqueidentifier NOT NULL REFERENCES org.Organizations(Id),
 UserId uniqueidentifier NULL, UserSessionId uniqueidentifier NULL, IdentityKey binary(32) NULL,
 Action varchar(60) NOT NULL, Outcome varchar(40) NOT NULL, CorrelationId varchar(64) NOT NULL,
 CreatedAtUtc datetime2(7) NOT NULL DEFAULT SYSUTCDATETIME(),
 FOREIGN KEY (OrganizationId,UserId) REFERENCES auth.Users(OrganizationId,Id),
 FOREIGN KEY (OrganizationId,UserSessionId) REFERENCES auth.UserSessions(OrganizationId,Id)
);
CREATE INDEX IX_AuthenticationAuditLogs_User ON auth.AuthenticationAuditLogs(OrganizationId,UserId,CreatedAtUtc);
INSERT INTO auth.Permissions(Id,Code,Description)
SELECT NEWID(),Code,Code FROM (VALUES
 ('employees.read'),('employees.create'),('employees.update'),
 ('attendance.read.own'),('attendance.read.all'),('attendance.read.team'),
 ('attendance.correction.create'),('attendance.correction.approve'),
 ('leave.request.create'),('leave.request.approve'),('holiday.manage'),
 ('salary.read.own'),('salary.manage'),('payroll.generate'),('payroll.approve'),('payroll.finalize'),
 ('reports.view'),('auditlogs.view'),('auth.sessions.manage'),('auth.permissions.manage')
) AS Catalog(Code);
-- No organization, user, role assignment or credential is seeded by a migration.
-- EmployeeId is an auth-owned eligibility projection until the Phase 4 employee FK exists.
