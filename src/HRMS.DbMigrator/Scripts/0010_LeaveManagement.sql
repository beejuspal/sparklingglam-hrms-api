CREATE SCHEMA [leave];
GO
CREATE TABLE [leave].Types (
 Id uniqueidentifier NOT NULL PRIMARY KEY,OrganizationId uniqueidentifier NOT NULL,Code varchar(40) NOT NULL,Name nvarchar(150) NOT NULL,IsActive bit NOT NULL,
 Version rowversion NOT NULL,UNIQUE(OrganizationId,Id),UNIQUE(OrganizationId,Code),FOREIGN KEY(OrganizationId) REFERENCES org.Organizations(Id)
);
CREATE TABLE [leave].Policies (
 Id uniqueidentifier NOT NULL PRIMARY KEY,OrganizationId uniqueidentifier NOT NULL,LeaveTypeId uniqueidentifier NOT NULL,Name nvarchar(150) NOT NULL,Revision int NOT NULL,EffectiveFrom date NOT NULL,
 AnnualEntitlement decimal(9,4) NOT NULL CHECK(AnnualEntitlement BETWEEN 0 AND 3650),MonthlyAccrual decimal(9,4) NOT NULL CHECK(MonthlyAccrual BETWEEN 0 AND 365),
 AccrualCalendar varchar(2) NOT NULL CHECK(AccrualCalendar IN ('AD','BS')),AccrualDay int NOT NULL CHECK(AccrualDay BETWEEN 0 AND 28),
 InitialCreditMode varchar(20) NOT NULL CHECK(InitialCreditMode IN ('Full','DailyProrated','None')),CarryForwardLimit decimal(9,4) NOT NULL CHECK(CarryForwardLimit BETWEEN 0 AND 3650),
 CarryForwardExpiryDays int NOT NULL CHECK(CarryForwardExpiryDays BETWEEN 0 AND 3660),IsPaid bit NOT NULL,AllowHalfDay bit NOT NULL,AllowNegativeBalance bit NOT NULL,
 ProbationDays int NOT NULL CHECK(ProbationDays BETWEEN 0 AND 3660),RequiresDocument bit NOT NULL,RequiresApproval bit NOT NULL,ExcludeHolidays bit NOT NULL,ExcludeWeeklyOff bit NOT NULL,
 AdvanceNoticeDays int NOT NULL CHECK(AdvanceNoticeDays BETWEEN 0 AND 366),BackdateLimitDays int NOT NULL CHECK(BackdateLimitDays BETWEEN 0 AND 366),IsActive bit NOT NULL,
 CreatedAtUtc datetime2(7) NOT NULL DEFAULT SYSUTCDATETIME(),CreatedByUserId uniqueidentifier NOT NULL,
 UNIQUE(OrganizationId,Id),UNIQUE(OrganizationId,LeaveTypeId,Revision),UNIQUE(OrganizationId,LeaveTypeId,EffectiveFrom),
 FOREIGN KEY(OrganizationId,LeaveTypeId) REFERENCES [leave].Types(OrganizationId,Id),FOREIGN KEY(OrganizationId,CreatedByUserId) REFERENCES auth.Users(OrganizationId,Id)
);
CREATE TABLE [leave].Assignments (
 Id uniqueidentifier NOT NULL PRIMARY KEY,OrganizationId uniqueidentifier NOT NULL,EmployeeId uniqueidentifier NOT NULL,LeaveTypeId uniqueidentifier NOT NULL,EffectiveFrom date NOT NULL,EffectiveTo date NULL,
 Version rowversion NOT NULL,CreatedByUserId uniqueidentifier NOT NULL,UNIQUE(OrganizationId,Id),UNIQUE(OrganizationId,EmployeeId,LeaveTypeId,EffectiveFrom),CHECK(EffectiveTo IS NULL OR EffectiveTo>EffectiveFrom),
 FOREIGN KEY(OrganizationId,EmployeeId) REFERENCES people.Employees(OrganizationId,Id),FOREIGN KEY(OrganizationId,LeaveTypeId) REFERENCES [leave].Types(OrganizationId,Id),FOREIGN KEY(OrganizationId,CreatedByUserId) REFERENCES auth.Users(OrganizationId,Id)
);
CREATE INDEX IX_LeaveAssignments_Effective ON [leave].Assignments(OrganizationId,EmployeeId,LeaveTypeId,EffectiveFrom,EffectiveTo);
CREATE TABLE [leave].Balances (
 Id uniqueidentifier NOT NULL PRIMARY KEY,OrganizationId uniqueidentifier NOT NULL,EmployeeId uniqueidentifier NOT NULL,LeaveTypeId uniqueidentifier NOT NULL,PeriodId uniqueidentifier NOT NULL,OpeningPolicyId uniqueidentifier NULL,
 AvailableUnits decimal(9,4) NOT NULL DEFAULT 0,ReservedUnits decimal(9,4) NOT NULL DEFAULT 0 CHECK(ReservedUnits>=0),
 CarryUnits decimal(9,4) NOT NULL DEFAULT 0 CHECK(CarryUnits>=0),ReservedCarryUnits decimal(9,4) NOT NULL DEFAULT 0 CHECK(ReservedCarryUnits>=0),CarryExpiresOn date NULL,
 Version rowversion NOT NULL,UNIQUE(OrganizationId,Id),UNIQUE(OrganizationId,EmployeeId,LeaveTypeId,PeriodId),CHECK(ReservedCarryUnits<=ReservedUnits AND ReservedCarryUnits<=CarryUnits),
 FOREIGN KEY(OrganizationId,EmployeeId) REFERENCES people.Employees(OrganizationId,Id),FOREIGN KEY(OrganizationId,LeaveTypeId) REFERENCES [leave].Types(OrganizationId,Id),FOREIGN KEY(OrganizationId,PeriodId) REFERENCES scheduling.YearPeriods(OrganizationId,Id),FOREIGN KEY(OrganizationId,OpeningPolicyId) REFERENCES [leave].Policies(OrganizationId,Id)
);
CREATE TABLE [leave].EvidenceFiles (
 Id uniqueidentifier NOT NULL PRIMARY KEY,OrganizationId uniqueidentifier NOT NULL,OwnerEmployeeId uniqueidentifier NOT NULL,CreatedByUserId uniqueidentifier NOT NULL,
 FileName nvarchar(150) NOT NULL,ContentType varchar(100) NOT NULL CHECK(ContentType IN ('image/png','application/pdf')),SizeBytes int NOT NULL CHECK(SizeBytes BETWEEN 1 AND 1048576),
 ContentHash binary(32) NOT NULL,Content varbinary(max) NOT NULL,CreatedAtUtc datetime2(7) NOT NULL DEFAULT SYSUTCDATETIME(),UNIQUE(OrganizationId,Id),UNIQUE(OrganizationId,Id,OwnerEmployeeId),CHECK(DATALENGTH(Content)=SizeBytes),
 FOREIGN KEY(OrganizationId,OwnerEmployeeId) REFERENCES people.Employees(OrganizationId,Id),FOREIGN KEY(OrganizationId,CreatedByUserId) REFERENCES auth.Users(OrganizationId,Id)
);
CREATE TABLE [leave].Requests (
 Id uniqueidentifier NOT NULL PRIMARY KEY,OrganizationId uniqueidentifier NOT NULL,EmployeeId uniqueidentifier NOT NULL,LeaveTypeId uniqueidentifier NOT NULL,
 StartDate date NOT NULL,EndDate date NOT NULL,DayPart varchar(4) NOT NULL CHECK(DayPart IN ('Full','AM','PM')),Units decimal(9,4) NOT NULL CHECK(Units>0),Reason nvarchar(2000) NOT NULL,
 Status varchar(24) NOT NULL CHECK(Status IN ('Pending','Approved','Rejected','Cancelled','CancellationPending')),AssignedApproverUserId uniqueidentifier NULL,ApproverAssignmentId uniqueidentifier NULL,IsDelegated bit NOT NULL DEFAULT 0,
 AttachmentId uniqueidentifier NULL,QuoteFingerprint varchar(64) NOT NULL,IdempotencyKey uniqueidentifier NOT NULL,PayloadHash varchar(64) NOT NULL,
 DecisionAtUtc datetime2(7) NULL,DecisionByUserId uniqueidentifier NULL,Remarks nvarchar(2000) NULL,CancellationReason nvarchar(2000) NULL,FinalActionVersion binary(8) NULL,LastAction varchar(40) NULL,
 CreatedAtUtc datetime2(7) NOT NULL DEFAULT SYSUTCDATETIME(),UpdatedAtUtc datetime2(7) NOT NULL DEFAULT SYSUTCDATETIME(),Version rowversion NOT NULL,
 UNIQUE(OrganizationId,Id),UNIQUE(OrganizationId,Id,EmployeeId),UNIQUE(OrganizationId,EmployeeId,IdempotencyKey),CHECK(EndDate>=StartDate),
 FOREIGN KEY(OrganizationId,EmployeeId) REFERENCES people.Employees(OrganizationId,Id),FOREIGN KEY(OrganizationId,LeaveTypeId) REFERENCES [leave].Types(OrganizationId,Id),
 FOREIGN KEY(OrganizationId,AssignedApproverUserId) REFERENCES auth.Users(OrganizationId,Id),FOREIGN KEY(OrganizationId,ApproverAssignmentId) REFERENCES people.ApprovalAssignments(OrganizationId,Id),
 FOREIGN KEY(OrganizationId,AttachmentId,EmployeeId) REFERENCES [leave].EvidenceFiles(OrganizationId,Id,OwnerEmployeeId),FOREIGN KEY(OrganizationId,DecisionByUserId) REFERENCES auth.Users(OrganizationId,Id)
);
CREATE INDEX IX_LeaveRequests_Inbox ON [leave].Requests(OrganizationId,Status,AssignedApproverUserId,CreatedAtUtc) INCLUDE(EmployeeId,LeaveTypeId,StartDate,EndDate);
CREATE INDEX IX_LeaveRequests_Employee ON [leave].Requests(OrganizationId,EmployeeId,CreatedAtUtc) INCLUDE(Status,StartDate,EndDate);
CREATE TABLE [leave].RequestDays (
 Id uniqueidentifier NOT NULL PRIMARY KEY,OrganizationId uniqueidentifier NOT NULL,RequestId uniqueidentifier NOT NULL,EmployeeId uniqueidentifier NOT NULL,BusinessDate date NOT NULL,
 DayPart varchar(4) NOT NULL CHECK(DayPart IN ('Full','AM','PM')),ChargeUnits decimal(9,4) NOT NULL CHECK(ChargeUnits IN (0,0.5,1)),CalendarKind varchar(24) NOT NULL,
 PolicyId uniqueidentifier NOT NULL,PeriodId uniqueidentifier NOT NULL,IsPaid bit NOT NULL,IsBlocking bit NOT NULL,CalendarSnapshotJson nvarchar(max) NOT NULL CHECK(ISJSON(CalendarSnapshotJson)=1),
 UNIQUE(OrganizationId,Id),UNIQUE(OrganizationId,RequestId,BusinessDate),FOREIGN KEY(OrganizationId,RequestId,EmployeeId) REFERENCES [leave].Requests(OrganizationId,Id,EmployeeId),
 FOREIGN KEY(OrganizationId,EmployeeId) REFERENCES people.Employees(OrganizationId,Id),FOREIGN KEY(OrganizationId,PolicyId) REFERENCES [leave].Policies(OrganizationId,Id),FOREIGN KEY(OrganizationId,PeriodId) REFERENCES scheduling.YearPeriods(OrganizationId,Id)
);
CREATE INDEX IX_LeaveDays_Overlap ON [leave].RequestDays(OrganizationId,EmployeeId,BusinessDate,IsBlocking) INCLUDE(DayPart,ChargeUnits,RequestId);
CREATE TABLE [leave].RequestAllocations (
 OrganizationId uniqueidentifier NOT NULL,RequestId uniqueidentifier NOT NULL,BalanceId uniqueidentifier NOT NULL,Units decimal(9,4) NOT NULL CHECK(Units>0),CarryUnits decimal(9,4) NOT NULL CHECK(CarryUnits>=0),CarryExpiresOn date NULL,
 PRIMARY KEY(OrganizationId,RequestId,BalanceId),CHECK(CarryUnits<=Units),FOREIGN KEY(OrganizationId,RequestId) REFERENCES [leave].Requests(OrganizationId,Id),FOREIGN KEY(OrganizationId,BalanceId) REFERENCES [leave].Balances(OrganizationId,Id)
);
CREATE TABLE [leave].Ledger (
 Id uniqueidentifier NOT NULL PRIMARY KEY,OrganizationId uniqueidentifier NOT NULL,BalanceId uniqueidentifier NOT NULL,RequestId uniqueidentifier NULL,
 Units decimal(9,4) NOT NULL,ReservedDelta decimal(9,4) NOT NULL,CarryDelta decimal(9,4) NOT NULL DEFAULT 0,ReservedCarryDelta decimal(9,4) NOT NULL DEFAULT 0,
 Kind varchar(40) NOT NULL,EffectiveDate date NOT NULL,Reason nvarchar(2000) NOT NULL,IdempotencyKey varchar(180) NOT NULL,ReversesTransactionId uniqueidentifier NULL,ActorUserId uniqueidentifier NULL,
 CreatedAtUtc datetime2(7) NOT NULL DEFAULT SYSUTCDATETIME(),UNIQUE(OrganizationId,Id),UNIQUE(OrganizationId,Id,BalanceId),UNIQUE(OrganizationId,IdempotencyKey),
 FOREIGN KEY(OrganizationId,BalanceId) REFERENCES [leave].Balances(OrganizationId,Id),FOREIGN KEY(OrganizationId,RequestId) REFERENCES [leave].Requests(OrganizationId,Id),FOREIGN KEY(OrganizationId,ReversesTransactionId,BalanceId) REFERENCES [leave].Ledger(OrganizationId,Id,BalanceId),FOREIGN KEY(OrganizationId,ActorUserId) REFERENCES auth.Users(OrganizationId,Id)
);
CREATE INDEX IX_LeaveLedger_Balance ON [leave].Ledger(OrganizationId,BalanceId,EffectiveDate,CreatedAtUtc);
CREATE TABLE [leave].History (
 Id uniqueidentifier NOT NULL PRIMARY KEY,OrganizationId uniqueidentifier NOT NULL,RequestId uniqueidentifier NULL,EntityId uniqueidentifier NOT NULL,ActorUserId uniqueidentifier NOT NULL,
 Action varchar(60) NOT NULL,Remarks nvarchar(2000) NULL,CreatedAtUtc datetime2(7) NOT NULL DEFAULT SYSUTCDATETIME(),
 FOREIGN KEY(OrganizationId,RequestId) REFERENCES [leave].Requests(OrganizationId,Id),FOREIGN KEY(OrganizationId,ActorUserId) REFERENCES auth.Users(OrganizationId,Id)
);
CREATE INDEX IX_LeaveHistory_Request ON [leave].History(OrganizationId,RequestId,CreatedAtUtc);
CREATE TABLE [leave].PeriodLocks (
 OrganizationId uniqueidentifier NOT NULL,PeriodId uniqueidentifier NOT NULL,IsLocked bit NOT NULL,Reason nvarchar(2000) NOT NULL,Version rowversion NOT NULL,
 PRIMARY KEY(OrganizationId,PeriodId),FOREIGN KEY(OrganizationId,PeriodId) REFERENCES scheduling.YearPeriods(OrganizationId,Id)
);
INSERT auth.Permissions(Id,Code,Description) VALUES
 (NEWID(),'leave.manage','Manage leave types, policy revisions, assignments and period locks'),(NEWID(),'leave.balance.manage','Adjust leave balances and run maintenance'),
 (NEWID(),'leave.read.own','Read own leave and balances'),(NEWID(),'leave.read.team','Read team leave summaries'),(NEWID(),'leave.read.all','Read organization leave'),(NEWID(),'leave.request.manage','Manage leave requests and approver reassignment');
DECLARE @Changed TABLE(OrganizationId uniqueidentifier,RoleId uniqueidentifier);
INSERT auth.RolePermissions(OrganizationId,RoleId,PermissionId)
OUTPUT inserted.OrganizationId,inserted.RoleId INTO @Changed
SELECT r.OrganizationId,r.Id,p.Id FROM auth.Roles r CROSS JOIN auth.Permissions p
WHERE ((r.Code IN ('SuperAdmin','AdminHR') AND p.Code IN ('leave.manage','leave.balance.manage','leave.read.all','leave.request.manage','leave.request.approve'))
 OR (r.Code IN ('Employee','Manager') AND p.Code IN ('leave.read.own','leave.request.create'))
 OR (r.Code='Manager' AND p.Code IN ('leave.read.team','leave.request.approve')))
AND NOT EXISTS(SELECT 1 FROM auth.RolePermissions rp WHERE rp.OrganizationId=r.OrganizationId AND rp.RoleId=r.Id AND rp.PermissionId=p.Id);
UPDATE u SET SecurityVersion=SecurityVersion+1,UpdatedAtUtc=SYSUTCDATETIME() FROM auth.Users u WHERE EXISTS(SELECT 1 FROM auth.UserRoles ur JOIN @Changed c ON c.OrganizationId=ur.OrganizationId AND c.RoleId=ur.RoleId WHERE ur.OrganizationId=u.OrganizationId AND ur.UserId=u.Id);
UPDATE s SET RevokedAtUtc=SYSUTCDATETIME(),RevocationReason='leave_role_permissions' FROM auth.UserSessions s JOIN auth.Users u ON u.OrganizationId=s.OrganizationId AND u.Id=s.UserId WHERE s.RevokedAtUtc IS NULL AND s.SecurityVersion<>u.SecurityVersion;
UPDATE t SET Status='Revoked',RevokedAtUtc=SYSUTCDATETIME() FROM auth.RefreshTokens t JOIN auth.UserSessions s ON s.OrganizationId=t.OrganizationId AND s.Id=t.UserSessionId WHERE t.Status='Active' AND s.RevokedAtUtc IS NOT NULL;
