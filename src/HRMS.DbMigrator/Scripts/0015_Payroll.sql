IF SCHEMA_ID('payroll') IS NULL EXEC('CREATE SCHEMA payroll');
GO
-- Statutory rates by BS fiscal year (named by its starting year, e.g. 2083 = FY 2083/84). A run uses the latest row at or before its year.
CREATE TABLE payroll.FiscalYearSettings (
 OrganizationId uniqueidentifier NOT NULL,FiscalYear int NOT NULL CHECK(FiscalYear BETWEEN 2000 AND 2200),
 SsfEmployeeRate decimal(7,4) NOT NULL CHECK(SsfEmployeeRate BETWEEN 0 AND 1),SsfEmployerRate decimal(7,4) NOT NULL CHECK(SsfEmployerRate BETWEEN 0 AND 1),
 SsfExemptsFirstSlab bit NOT NULL,RetirementDeductionCap decimal(18,2) NULL CHECK(RetirementDeductionCap>=0),
 UpdatedByUserId uniqueidentifier NULL,UpdatedAtUtc datetime2(7) NOT NULL DEFAULT SYSUTCDATETIME(),Version rowversion NOT NULL,
 PRIMARY KEY(OrganizationId,FiscalYear),FOREIGN KEY(OrganizationId) REFERENCES org.Organizations(Id),
 FOREIGN KEY(OrganizationId,UpdatedByUserId) REFERENCES auth.Users(OrganizationId,Id)
);
-- Income tax bands per fiscal year and tax status. Intentionally not seeded: HR enters the year's slabs. No slabs means TDS 0 with a warning.
CREATE TABLE payroll.TaxSlabs (
 Id uniqueidentifier NOT NULL PRIMARY KEY,OrganizationId uniqueidentifier NOT NULL,FiscalYear int NOT NULL,TaxStatus varchar(8) NOT NULL CHECK(TaxStatus IN ('Single','Married')),
 SortOrder int NOT NULL CHECK(SortOrder BETWEEN 1 AND 20),UpperLimit decimal(18,2) NULL CHECK(UpperLimit>0),Rate decimal(7,4) NOT NULL CHECK(Rate BETWEEN 0 AND 1),
 UNIQUE(OrganizationId,FiscalYear,TaxStatus,SortOrder),FOREIGN KEY(OrganizationId) REFERENCES org.Organizations(Id)
);
-- Effective-dated salary per employee. Revisions are append-only; a run uses the latest revision effective on the month's last day.
CREATE TABLE payroll.SalaryStructures (
 Id uniqueidentifier NOT NULL PRIMARY KEY,OrganizationId uniqueidentifier NOT NULL,EmployeeId uniqueidentifier NOT NULL,EffectiveFrom date NOT NULL,
 BasicMonthly decimal(18,2) NOT NULL CHECK(BasicMonthly>=0),SsfEnrolled bit NOT NULL,CitMonthly decimal(18,2) NOT NULL DEFAULT 0 CHECK(CitMonthly>=0),
 TaxStatus varchar(8) NOT NULL CHECK(TaxStatus IN ('Single','Married')),CreatedByUserId uniqueidentifier NOT NULL,CreatedAtUtc datetime2(7) NOT NULL DEFAULT SYSUTCDATETIME(),
 UNIQUE(OrganizationId,Id),UNIQUE(OrganizationId,EmployeeId,EffectiveFrom),
 FOREIGN KEY(OrganizationId,EmployeeId) REFERENCES people.Employees(OrganizationId,Id),FOREIGN KEY(OrganizationId,CreatedByUserId) REFERENCES auth.Users(OrganizationId,Id)
);
CREATE TABLE payroll.SalaryComponents (
 Id uniqueidentifier NOT NULL PRIMARY KEY,OrganizationId uniqueidentifier NOT NULL,StructureId uniqueidentifier NOT NULL,
 Kind varchar(10) NOT NULL CHECK(Kind IN ('Allowance','Deduction')),Name nvarchar(100) NOT NULL,Amount decimal(18,2) NOT NULL CHECK(Amount>=0),SortOrder int NOT NULL,
 FOREIGN KEY(OrganizationId,StructureId) REFERENCES payroll.SalaryStructures(OrganizationId,Id)
);
CREATE INDEX IX_SalaryComponents_Structure ON payroll.SalaryComponents(OrganizationId,StructureId,SortOrder);
-- One run per BS month. Draft -> Submitted -> Approved (or back to Draft on rejection). Approved runs lock FromDate..ToDate.
CREATE TABLE payroll.Runs (
 Id uniqueidentifier NOT NULL PRIMARY KEY,OrganizationId uniqueidentifier NOT NULL,BsYear int NOT NULL,BsMonth int NOT NULL CHECK(BsMonth BETWEEN 1 AND 12),FiscalYear int NOT NULL,
 FromDate date NOT NULL,ToDate date NOT NULL,MonthDays int NOT NULL CHECK(MonthDays BETWEEN 29 AND 32),
 Status varchar(12) NOT NULL CHECK(Status IN ('Draft','Submitted','Approved')),WarningsJson nvarchar(max) NOT NULL CHECK(ISJSON(WarningsJson)=1),
 CreatedByUserId uniqueidentifier NOT NULL,CreatedAtUtc datetime2(7) NOT NULL DEFAULT SYSUTCDATETIME(),CalculatedAtUtc datetime2(7) NOT NULL,
 SubmittedByUserId uniqueidentifier NULL,SubmittedAtUtc datetime2(7) NULL,ApprovedByUserId uniqueidentifier NULL,ApprovedAtUtc datetime2(7) NULL,
 UpdatedAtUtc datetime2(7) NOT NULL DEFAULT SYSUTCDATETIME(),Version rowversion NOT NULL,
 UNIQUE(OrganizationId,Id),UNIQUE(OrganizationId,BsYear,BsMonth),CHECK(ToDate>=FromDate),
 CHECK(ApprovedByUserId IS NULL OR (SubmittedByUserId IS NOT NULL AND ApprovedByUserId<>SubmittedByUserId)),
 CHECK((Status='Approved' AND ApprovedByUserId IS NOT NULL) OR (Status<>'Approved' AND ApprovedByUserId IS NULL)),
 FOREIGN KEY(OrganizationId,CreatedByUserId) REFERENCES auth.Users(OrganizationId,Id),FOREIGN KEY(OrganizationId,SubmittedByUserId) REFERENCES auth.Users(OrganizationId,Id),
 FOREIGN KEY(OrganizationId,ApprovedByUserId) REFERENCES auth.Users(OrganizationId,Id)
);
CREATE INDEX IX_PayrollRuns_Period ON payroll.Runs(OrganizationId,Status,FromDate,ToDate);
CREATE TABLE payroll.RunLines (
 Id uniqueidentifier NOT NULL PRIMARY KEY,OrganizationId uniqueidentifier NOT NULL,RunId uniqueidentifier NOT NULL,EmployeeId uniqueidentifier NOT NULL,StructureId uniqueidentifier NOT NULL,
 PaidDays decimal(9,4) NOT NULL,AbsentDays decimal(9,4) NOT NULL,BasicMonthly decimal(18,2) NOT NULL,EarnedBasic decimal(18,2) NOT NULL,Allowances decimal(18,2) NOT NULL,
 IncludeFestival bit NOT NULL,FestivalAmount decimal(18,2) NULL CHECK(FestivalAmount>=0),Festival decimal(18,2) NOT NULL,Gross decimal(18,2) NOT NULL,
 SsfEmployee decimal(18,2) NOT NULL,SsfEmployer decimal(18,2) NOT NULL,Cit decimal(18,2) NOT NULL,Tds decimal(18,2) NOT NULL,OtherDeductions decimal(18,2) NOT NULL,
 TotalDeductions decimal(18,2) NOT NULL,Net decimal(18,2) NOT NULL,ItemsJson nvarchar(max) NOT NULL CHECK(ISJSON(ItemsJson)=1),WarningsJson nvarchar(max) NOT NULL CHECK(ISJSON(WarningsJson)=1),
 UNIQUE(OrganizationId,Id),UNIQUE(OrganizationId,RunId,EmployeeId),
 FOREIGN KEY(OrganizationId,RunId) REFERENCES payroll.Runs(OrganizationId,Id),FOREIGN KEY(OrganizationId,EmployeeId) REFERENCES people.Employees(OrganizationId,Id),
 FOREIGN KEY(OrganizationId,StructureId) REFERENCES payroll.SalaryStructures(OrganizationId,Id)
);
CREATE INDEX IX_PayrollRunLines_Employee ON payroll.RunLines(OrganizationId,EmployeeId,RunId);
CREATE TABLE payroll.RunHistory (
 Id uniqueidentifier NOT NULL PRIMARY KEY,OrganizationId uniqueidentifier NOT NULL,RunId uniqueidentifier NOT NULL,ActorUserId uniqueidentifier NOT NULL,
 Action varchar(20) NOT NULL,Remarks nvarchar(2000) NULL,CreatedAtUtc datetime2(7) NOT NULL DEFAULT SYSUTCDATETIME(),
 FOREIGN KEY(OrganizationId,RunId) REFERENCES payroll.Runs(OrganizationId,Id),FOREIGN KEY(OrganizationId,ActorUserId) REFERENCES auth.Users(OrganizationId,Id)
);
CREATE INDEX IX_PayrollRunHistory_Run ON payroll.RunHistory(OrganizationId,RunId,CreatedAtUtc);
GO
-- SSF: employee 11% and employer 20% of basic, from FY 2083/84 until HR records a change.
INSERT payroll.FiscalYearSettings(OrganizationId,FiscalYear,SsfEmployeeRate,SsfEmployerRate,SsfExemptsFirstSlab,RetirementDeductionCap)
SELECT o.Id,2083,0.11,0.20,1,NULL FROM org.Organizations o;

INSERT auth.Permissions(Id,Code,Description) SELECT NEWID(),v.Code,v.Description FROM (VALUES
 ('salary.manage','Manage salary structures, payroll settings and payroll runs; read all payslips'),
 ('salary.read.own','Read own salary structure and approved payslips'),
 ('payroll.approve','Approve or reject a submitted payroll run')) v(Code,Description)
WHERE NOT EXISTS(SELECT 1 FROM auth.Permissions p WHERE p.Code=v.Code);
DECLARE @Changed TABLE(OrganizationId uniqueidentifier,RoleId uniqueidentifier);
INSERT auth.RolePermissions(OrganizationId,RoleId,PermissionId)
OUTPUT inserted.OrganizationId,inserted.RoleId INTO @Changed
SELECT r.OrganizationId,r.Id,p.Id FROM auth.Roles r CROSS JOIN auth.Permissions p
WHERE ((r.Code IN ('SuperAdmin','AdminHR','Finance') AND p.Code='salary.manage')
 OR (r.Code IN ('Employee','Manager','AdminHR','Finance') AND p.Code='salary.read.own')
 OR (r.Code='SuperAdmin' AND p.Code='payroll.approve'))
AND NOT EXISTS(SELECT 1 FROM auth.RolePermissions rp WHERE rp.OrganizationId=r.OrganizationId AND rp.RoleId=r.Id AND rp.PermissionId=p.Id);
UPDATE u SET SecurityVersion=SecurityVersion+1,UpdatedAtUtc=SYSUTCDATETIME() FROM auth.Users u
WHERE EXISTS(SELECT 1 FROM auth.UserRoles ur JOIN @Changed c ON c.OrganizationId=ur.OrganizationId AND c.RoleId=ur.RoleId WHERE ur.OrganizationId=u.OrganizationId AND ur.UserId=u.Id);
UPDATE s SET RevokedAtUtc=SYSUTCDATETIME(),RevocationReason='payroll_permissions' FROM auth.UserSessions s
JOIN auth.Users u ON u.OrganizationId=s.OrganizationId AND u.Id=s.UserId WHERE s.RevokedAtUtc IS NULL AND s.SecurityVersion<>u.SecurityVersion;
UPDATE t SET Status='Revoked',RevokedAtUtc=SYSUTCDATETIME() FROM auth.RefreshTokens t JOIN auth.UserSessions s
ON s.OrganizationId=t.OrganizationId AND s.Id=t.UserSessionId WHERE t.Status='Active' AND s.RevokedAtUtc IS NOT NULL;
