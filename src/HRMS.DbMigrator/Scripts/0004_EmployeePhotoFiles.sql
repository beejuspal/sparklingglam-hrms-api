CREATE SCHEMA files;
GO
CREATE TABLE files.FileObjects (
 Id uniqueidentifier NOT NULL PRIMARY KEY,
 OrganizationId uniqueidentifier NOT NULL REFERENCES org.Organizations(Id),
 ContentType varchar(100) NOT NULL CHECK(ContentType='image/png'),
 SizeBytes int NOT NULL CHECK(SizeBytes BETWEEN 1 AND 262144),
 ContentHash binary(32) NOT NULL,
 Content varbinary(max) NOT NULL,
 CreatedByUserId uniqueidentifier NOT NULL,
 CreatedAtUtc datetime2(7) NOT NULL DEFAULT SYSUTCDATETIME(),
 Version rowversion NOT NULL,
 UNIQUE(OrganizationId,Id),
 FOREIGN KEY(OrganizationId,CreatedByUserId) REFERENCES auth.Users(OrganizationId,Id),
 CHECK(DATALENGTH(Content)=SizeBytes)
);
ALTER TABLE people.Employees ADD CONSTRAINT FK_Employees_Photo
 FOREIGN KEY(OrganizationId,PhotoFileObjectId) REFERENCES files.FileObjects(OrganizationId,Id);
