CREATE SCHEMA scheduling;
GO
CREATE TABLE scheduling.WorkShifts (
 Id uniqueidentifier NOT NULL PRIMARY KEY,OrganizationId uniqueidentifier NOT NULL,Code varchar(40) NOT NULL,Name nvarchar(150) NOT NULL,
 CreatedAtUtc datetime2(7) NOT NULL DEFAULT SYSUTCDATETIME(),UpdatedAtUtc datetime2(7) NOT NULL DEFAULT SYSUTCDATETIME(),Version rowversion NOT NULL,
 UNIQUE(OrganizationId,Id),UNIQUE(OrganizationId,Code),FOREIGN KEY(OrganizationId) REFERENCES org.Organizations(Id)
);
CREATE TABLE scheduling.ShiftRevisions (
 Id uniqueidentifier NOT NULL PRIMARY KEY,OrganizationId uniqueidentifier NOT NULL,ShiftId uniqueidentifier NOT NULL,Name nvarchar(150) NOT NULL,
 EffectiveFrom date NOT NULL,TimeZoneId varchar(100) NOT NULL,StartTime time(0) NOT NULL,EndTime time(0) NOT NULL,
 WorkingDaysMask tinyint NOT NULL CHECK(WorkingDaysMask<=127),GraceMinutes int NOT NULL CHECK(GraceMinutes BETWEEN 0 AND 1440),
 FullDayMinutes int NOT NULL CHECK(FullDayMinutes BETWEEN 1 AND 1440),HalfDayMinutes int NOT NULL,
 OvertimeEligible bit NOT NULL,OptionalHolidayQuota int NOT NULL CHECK(OptionalHolidayQuota BETWEEN 0 AND 366),IsActive bit NOT NULL,
 CreatedAtUtc datetime2(7) NOT NULL DEFAULT SYSUTCDATETIME(),CreatedByUserId uniqueidentifier NOT NULL,
 UNIQUE(OrganizationId,Id),UNIQUE(OrganizationId,ShiftId,EffectiveFrom),CHECK(StartTime<>EndTime),CHECK(HalfDayMinutes BETWEEN 1 AND FullDayMinutes),
 FOREIGN KEY(OrganizationId,ShiftId) REFERENCES scheduling.WorkShifts(OrganizationId,Id),FOREIGN KEY(OrganizationId,CreatedByUserId) REFERENCES auth.Users(OrganizationId,Id)
);
CREATE INDEX IX_ShiftRevisions_Date ON scheduling.ShiftRevisions(OrganizationId,ShiftId,EffectiveFrom DESC);
CREATE TABLE scheduling.EmployeeShiftAssignments (
 Id uniqueidentifier NOT NULL PRIMARY KEY,OrganizationId uniqueidentifier NOT NULL,EmployeeId uniqueidentifier NOT NULL,ShiftId uniqueidentifier NOT NULL,
 EffectiveFrom date NOT NULL,EffectiveTo date NULL,CreatedAtUtc datetime2(7) NOT NULL DEFAULT SYSUTCDATETIME(),CreatedByUserId uniqueidentifier NOT NULL,Version rowversion NOT NULL,
 UNIQUE(OrganizationId,Id),UNIQUE(OrganizationId,EmployeeId,EffectiveFrom),CHECK(EffectiveTo IS NULL OR EffectiveTo>EffectiveFrom),
 FOREIGN KEY(OrganizationId,EmployeeId) REFERENCES people.Employees(OrganizationId,Id),FOREIGN KEY(OrganizationId,ShiftId) REFERENCES scheduling.WorkShifts(OrganizationId,Id),
 FOREIGN KEY(OrganizationId,CreatedByUserId) REFERENCES auth.Users(OrganizationId,Id)
);
CREATE INDEX IX_EmployeeShiftAssignments_Date ON scheduling.EmployeeShiftAssignments(OrganizationId,EmployeeId,EffectiveFrom,EffectiveTo);
CREATE TABLE scheduling.Holidays (
 Id uniqueidentifier NOT NULL PRIMARY KEY,OrganizationId uniqueidentifier NOT NULL,Name nvarchar(150) NOT NULL,Date date NOT NULL,Description nvarchar(2000) NOT NULL,
 Type varchar(16) NOT NULL CHECK(Type IN ('Mandatory','Optional')),IsPaid bit NOT NULL,IsActive bit NOT NULL,
 Recurrence varchar(24) NOT NULL CHECK(Recurrence IN ('None','AnnualGregorian','AnnualBikramSambat')),
 DepartmentId uniqueidentifier NULL,WorkLocationId uniqueidentifier NULL,CreatedAtUtc datetime2(7) NOT NULL DEFAULT SYSUTCDATETIME(),UpdatedAtUtc datetime2(7) NOT NULL DEFAULT SYSUTCDATETIME(),Version rowversion NOT NULL,
 UNIQUE(OrganizationId,Id),FOREIGN KEY(OrganizationId) REFERENCES org.Organizations(Id),
 FOREIGN KEY(OrganizationId,DepartmentId) REFERENCES people.Departments(OrganizationId,Id),FOREIGN KEY(OrganizationId,WorkLocationId) REFERENCES people.WorkLocations(OrganizationId,Id)
);
CREATE INDEX IX_Holidays_Date ON scheduling.Holidays(OrganizationId,Date,IsActive);
CREATE TABLE scheduling.SpecialWorkingDays (
 Id uniqueidentifier NOT NULL PRIMARY KEY,OrganizationId uniqueidentifier NOT NULL,Date date NOT NULL,EmployeeId uniqueidentifier NULL,IsPaid bit NOT NULL,Reason nvarchar(2000) NOT NULL,IsActive bit NOT NULL,
 CreatedAtUtc datetime2(7) NOT NULL DEFAULT SYSUTCDATETIME(),UpdatedAtUtc datetime2(7) NOT NULL DEFAULT SYSUTCDATETIME(),Version rowversion NOT NULL,
 UNIQUE(OrganizationId,Id),FOREIGN KEY(OrganizationId) REFERENCES org.Organizations(Id),FOREIGN KEY(OrganizationId,EmployeeId) REFERENCES people.Employees(OrganizationId,Id)
);
CREATE UNIQUE INDEX UQ_SpecialWorkingDays_Scope ON scheduling.SpecialWorkingDays(OrganizationId,Date,EmployeeId) WHERE IsActive=1;
CREATE TABLE scheduling.YearPeriods (
 Id uniqueidentifier NOT NULL PRIMARY KEY,OrganizationId uniqueidentifier NOT NULL,Kind varchar(12) NOT NULL CHECK(Kind IN ('Fiscal','Leave')),Name nvarchar(150) NOT NULL,
 FromDate date NOT NULL,ToDate date NOT NULL,CHECK(ToDate>FromDate),CreatedAtUtc datetime2(7) NOT NULL DEFAULT SYSUTCDATETIME(),UpdatedAtUtc datetime2(7) NOT NULL DEFAULT SYSUTCDATETIME(),Version rowversion NOT NULL,
 UNIQUE(OrganizationId,Id),UNIQUE(OrganizationId,Kind,FromDate),FOREIGN KEY(OrganizationId) REFERENCES org.Organizations(Id)
);
CREATE TABLE scheduling.OptionalHolidaySelections (
 Id uniqueidentifier NOT NULL PRIMARY KEY,OrganizationId uniqueidentifier NOT NULL,EmployeeId uniqueidentifier NOT NULL,HolidayId uniqueidentifier NOT NULL,Date date NOT NULL,PeriodId uniqueidentifier NOT NULL,
 Status varchar(12) NOT NULL CHECK(Status IN ('Selected','Cancelled')),CreatedAtUtc datetime2(7) NOT NULL DEFAULT SYSUTCDATETIME(),UpdatedAtUtc datetime2(7) NOT NULL DEFAULT SYSUTCDATETIME(),Version rowversion NOT NULL,
 UNIQUE(OrganizationId,Id),FOREIGN KEY(OrganizationId,EmployeeId) REFERENCES people.Employees(OrganizationId,Id),FOREIGN KEY(OrganizationId,HolidayId) REFERENCES scheduling.Holidays(OrganizationId,Id),
 FOREIGN KEY(OrganizationId,PeriodId) REFERENCES scheduling.YearPeriods(OrganizationId,Id)
);
CREATE UNIQUE INDEX UQ_OptionalSelections_ActiveDate ON scheduling.OptionalHolidaySelections(OrganizationId,EmployeeId,Date) WHERE Status='Selected';
CREATE INDEX IX_OptionalSelections_Period ON scheduling.OptionalHolidaySelections(OrganizationId,EmployeeId,PeriodId,Status);
CREATE TABLE scheduling.ChangeAuditLogs (
 Id uniqueidentifier NOT NULL PRIMARY KEY,OrganizationId uniqueidentifier NOT NULL,ActorUserId uniqueidentifier NOT NULL,EntityId uniqueidentifier NOT NULL,Action varchar(60) NOT NULL,
 OriginalValuesJson nvarchar(max) NULL CHECK(OriginalValuesJson IS NULL OR ISJSON(OriginalValuesJson)=1),NewValuesJson nvarchar(max) NULL CHECK(NewValuesJson IS NULL OR ISJSON(NewValuesJson)=1),CreatedAtUtc datetime2(7) NOT NULL DEFAULT SYSUTCDATETIME(),
 FOREIGN KEY(OrganizationId,ActorUserId) REFERENCES auth.Users(OrganizationId,Id)
);
CREATE INDEX IX_SchedulingAudit_Entity ON scheduling.ChangeAuditLogs(OrganizationId,EntityId,CreatedAtUtc);
ALTER TABLE attendance.AttendanceRecords ADD ShiftRevisionId uniqueidentifier NULL,ShiftName nvarchar(150) NULL,ScheduledStartUtc datetime2(7) NULL,ScheduledEndUtc datetime2(7) NULL;
GO
ALTER TABLE attendance.AttendanceRecords ADD CONSTRAINT CK_AttendanceRecords_ScheduleSnapshot CHECK((ScheduledStartUtc IS NULL AND ScheduledEndUtc IS NULL AND ShiftRevisionId IS NULL) OR (ScheduledStartUtc IS NOT NULL AND ScheduledEndUtc IS NOT NULL AND ScheduledEndUtc>ScheduledStartUtc));
ALTER TABLE attendance.AttendanceRecords ADD CONSTRAINT FK_AttendanceRecords_ShiftRevision FOREIGN KEY(OrganizationId,ShiftRevisionId) REFERENCES scheduling.ShiftRevisions(OrganizationId,Id);

INSERT auth.Permissions(Id,Code,Description) VALUES(NEWID(),'scheduling.manage','Manage effective work shifts, calendars and scheduling policy'),(NEWID(),'holiday.select.own','Select or cancel own eligible optional holidays');
DECLARE @Changed TABLE(OrganizationId uniqueidentifier,RoleId uniqueidentifier);
INSERT auth.RolePermissions(OrganizationId,RoleId,PermissionId)
OUTPUT inserted.OrganizationId,inserted.RoleId INTO @Changed
SELECT r.OrganizationId,r.Id,p.Id FROM auth.Roles r CROSS JOIN auth.Permissions p
WHERE ((r.Code IN ('SuperAdmin','AdminHR') AND p.Code IN ('scheduling.manage','holiday.manage')) OR (r.Code IN ('Employee','Manager') AND p.Code='holiday.select.own'))
AND NOT EXISTS(SELECT 1 FROM auth.RolePermissions rp WHERE rp.OrganizationId=r.OrganizationId AND rp.RoleId=r.Id AND rp.PermissionId=p.Id);
UPDATE u SET SecurityVersion=SecurityVersion+1,UpdatedAtUtc=SYSUTCDATETIME() FROM auth.Users u WHERE EXISTS(SELECT 1 FROM auth.UserRoles ur JOIN @Changed c ON c.OrganizationId=ur.OrganizationId AND c.RoleId=ur.RoleId WHERE ur.OrganizationId=u.OrganizationId AND ur.UserId=u.Id);
UPDATE s SET RevokedAtUtc=SYSUTCDATETIME(),RevocationReason='scheduling_role_permissions' FROM auth.UserSessions s JOIN auth.Users u ON u.OrganizationId=s.OrganizationId AND u.Id=s.UserId WHERE s.RevokedAtUtc IS NULL AND s.SecurityVersion<>u.SecurityVersion;
UPDATE t SET Status='Revoked',RevokedAtUtc=SYSUTCDATETIME() FROM auth.RefreshTokens t JOIN auth.UserSessions s ON s.OrganizationId=t.OrganizationId AND s.Id=t.UserSessionId WHERE t.Status='Active' AND s.RevokedAtUtc IS NOT NULL;
