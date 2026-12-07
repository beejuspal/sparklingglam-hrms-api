-- Unpaid leave (owner decision, 7 Dec 2026): a leave type that needs normal approval, does not use the shared yearly pool,
-- is never blocked by the balance, and is deducted in payroll. Casual, Sick and Bereavement stay paid.
-- The 0010-era 'UL' type (inactive since 0014) is reactivated; organizations without one get it.
-- Payroll run lines record unpaid-leave days separately from absent days.

ALTER TABLE [leave].Types ADD IsPaid bit NOT NULL CONSTRAINT DF_LeaveTypes_IsPaid DEFAULT 1;
GO

UPDATE [leave].Types SET IsPaid=0, IsActive=1, Name=N'Unpaid Leave' WHERE Code='UL';
INSERT [leave].Types(Id,OrganizationId,Code,Name,IsActive,ExceedPolicy,IsPaid)
SELECT NEWID(),o.Id,'UL',N'Unpaid Leave',1,'Block',0 FROM org.Organizations o
WHERE NOT EXISTS(SELECT 1 FROM [leave].Types t WHERE t.OrganizationId=o.Id AND t.Code='UL');
GO

ALTER TABLE payroll.RunLines ADD UnpaidLeaveDays decimal(9,4) NOT NULL CONSTRAINT DF_RunLines_UnpaidLeaveDays DEFAULT 0;
GO
