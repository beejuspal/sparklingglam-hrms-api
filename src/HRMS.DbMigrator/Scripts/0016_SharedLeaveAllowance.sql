-- One shared yearly leave allowance per organization (default 12 working days per BS fiscal year),
-- used by all leave types together. Replaces the per-type YearlyDays added in 0014.
-- Leave types stay for categorisation and their ExceedPolicy (Casual/Sick Block, Bereavement Warn).

CREATE TABLE [leave].Settings
(
    OrganizationId uniqueidentifier NOT NULL CONSTRAINT PK_LeaveSettings PRIMARY KEY
        CONSTRAINT FK_LeaveSettings_Organization FOREIGN KEY REFERENCES org.Organizations(Id),
    YearlyDays decimal(9,4) NOT NULL CONSTRAINT DF_LeaveSettings_YearlyDays DEFAULT 12
        CONSTRAINT CK_LeaveSettings_YearlyDays CHECK(YearlyDays BETWEEN 0 AND 366),
    UpdatedAtUtc datetime2(3) NOT NULL CONSTRAINT DF_LeaveSettings_UpdatedAtUtc DEFAULT SYSUTCDATETIME(),
    UpdatedByUserId uniqueidentifier NULL,
    Version rowversion NOT NULL
);
GO

INSERT [leave].Settings(OrganizationId,YearlyDays)
SELECT o.Id,12 FROM org.Organizations o
WHERE NOT EXISTS(SELECT 1 FROM [leave].Settings s WHERE s.OrganizationId=o.Id);
GO

ALTER TABLE [leave].Types DROP CONSTRAINT CK_LeaveTypes_YearlyDays;
ALTER TABLE [leave].Types DROP CONSTRAINT DF_LeaveTypes_YearlyDays;
ALTER TABLE [leave].Types DROP COLUMN YearlyDays;
GO
