CREATE SCHEMA org;
GO
CREATE TABLE org.Organizations
(
    Id uniqueidentifier NOT NULL,
    Code varchar(40) NOT NULL,
    Name nvarchar(200) NOT NULL,
    TimeZoneId varchar(100) NOT NULL,
    Currency char(3) NOT NULL,
    Status varchar(16) NOT NULL,
    CreatedAtUtc datetime2(7) NOT NULL CONSTRAINT DF_Organizations_CreatedAtUtc DEFAULT SYSUTCDATETIME(),
    UpdatedAtUtc datetime2(7) NOT NULL CONSTRAINT DF_Organizations_UpdatedAtUtc DEFAULT SYSUTCDATETIME(),
    CreatedByUserId uniqueidentifier NULL,
    UpdatedByUserId uniqueidentifier NULL,
    Version rowversion NOT NULL,
    CONSTRAINT PK_Organizations PRIMARY KEY (Id),
    CONSTRAINT UQ_Organizations_Code UNIQUE (Code),
    CONSTRAINT CK_Organizations_Status CHECK (Status IN ('Active', 'Inactive')),
    CONSTRAINT CK_Organizations_Code CHECK (LEN(LTRIM(RTRIM(Code))) > 0),
    CONSTRAINT CK_Organizations_Name CHECK (LEN(LTRIM(RTRIM(Name))) > 0)
);
-- User actor foreign keys will be added once Users exists in Phase 3.
-- No organization is seeded: legal identity and configured policies are explicit inputs.
