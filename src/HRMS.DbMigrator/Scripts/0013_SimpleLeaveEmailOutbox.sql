-- The earlier leave outbox remains historical. New simple requests have a separate
-- queue so no request or notification from the retired accounting workflow is reinterpreted.
CREATE TABLE notify.SimpleLeaveEmailOutbox (
 Id uniqueidentifier NOT NULL PRIMARY KEY,
 OrganizationId uniqueidentifier NOT NULL,
 LeaveRequestId uniqueidentifier NOT NULL,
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
 UNIQUE(OrganizationId,Id),
 UNIQUE(OrganizationId,EventKey),
 FOREIGN KEY(OrganizationId,LeaveRequestId) REFERENCES [leave].SimpleRequests(OrganizationId,Id),
 FOREIGN KEY(OrganizationId,RecipientUserId) REFERENCES auth.Users(OrganizationId,Id),
 CHECK((Status='Processing' AND LeaseOwner IS NOT NULL AND LeaseUntilUtc IS NOT NULL) OR
       (Status<>'Processing' AND LeaseOwner IS NULL AND LeaseUntilUtc IS NULL)),
 CHECK((Status='Sent' AND SentAtUtc IS NOT NULL) OR (Status<>'Sent' AND SentAtUtc IS NULL))
);
CREATE INDEX IX_SimpleLeaveEmailOutbox_Dispatch ON notify.SimpleLeaveEmailOutbox(OrganizationId,Status,NextAttemptAtUtc,CreatedAtUtc)
 INCLUDE(AttemptCount,LeaseUntilUtc,LeaveRequestId,RecipientUserId);
CREATE INDEX IX_SimpleLeaveEmailOutbox_Request ON notify.SimpleLeaveEmailOutbox(OrganizationId,LeaveRequestId,CreatedAtUtc)
 INCLUDE(RecipientUserId,Status,AttemptCount,SafeFailureCode,SentAtUtc);
