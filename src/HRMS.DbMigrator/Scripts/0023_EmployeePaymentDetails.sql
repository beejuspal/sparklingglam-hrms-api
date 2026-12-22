-- Tax, social security and bank details used to pay and report on an employee. All optional; only HR and the employee see them.
ALTER TABLE people.Employees ADD
 PanNumber varchar(20) NULL,
 SsfNumber varchar(30) NULL,
 BankName nvarchar(100) NULL,
 BankAccountName nvarchar(150) NULL,
 BankAccountNumber varchar(40) NULL;

-- Email queue telling an employee their payslip is ready (no amounts in the email). Same delivery rules as the other email queues.
CREATE TABLE notify.PayslipEmailOutbox (
 Id uniqueidentifier NOT NULL PRIMARY KEY,
 OrganizationId uniqueidentifier NOT NULL,
 RunLineId uniqueidentifier NOT NULL,
 RecipientUserId uniqueidentifier NOT NULL,
 EventKey varchar(160) NOT NULL,
 Status varchar(16) NOT NULL CHECK(Status IN ('Pending','Processing','Sent','Failed','Suppressed')),
 AttemptCount int NOT NULL DEFAULT 0 CHECK(AttemptCount BETWEEN 0 AND 8),
 NextAttemptAtUtc datetime2(7) NOT NULL,
 LeaseOwner varchar(32) NULL,
 LeaseUntilUtc datetime2(7) NULL,
 SafeFailureCode varchar(32) NULL,
 CreatedAtUtc datetime2(7) NOT NULL DEFAULT SYSUTCDATETIME(),
 SentAtUtc datetime2(7) NULL,
 UNIQUE(OrganizationId,EventKey),
 FOREIGN KEY(OrganizationId,RecipientUserId) REFERENCES auth.Users(OrganizationId,Id),
 CHECK((Status='Processing' AND LeaseOwner IS NOT NULL AND LeaseUntilUtc IS NOT NULL) OR
       (Status<>'Processing' AND LeaseOwner IS NULL AND LeaseUntilUtc IS NULL)),
 CHECK((Status='Sent' AND SentAtUtc IS NOT NULL) OR (Status<>'Sent' AND SentAtUtc IS NULL))
);
CREATE INDEX IX_PayslipEmailOutbox_Dispatch ON notify.PayslipEmailOutbox(OrganizationId,Status,NextAttemptAtUtc,CreatedAtUtc)
 INCLUDE(AttemptCount,LeaseUntilUtc,RunLineId,RecipientUserId);
