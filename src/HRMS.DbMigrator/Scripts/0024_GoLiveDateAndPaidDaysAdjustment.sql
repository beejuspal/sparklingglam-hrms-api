-- The day the organization started using the system. Days before it are not counted in attendance summaries or payroll.
ALTER TABLE org.Organizations ADD GoLiveDate date NULL;
GO
-- HR can raise or lower an employee's paid days on a draft payroll line, with a reason. It survives recalculation.
ALTER TABLE payroll.RunLines ADD
 AdjustmentDays decimal(5,1) NOT NULL CONSTRAINT DF_RunLines_AdjustmentDays DEFAULT 0 CONSTRAINT CK_RunLines_AdjustmentDays CHECK(AdjustmentDays BETWEEN -31 AND 31 AND AdjustmentDays*2=ROUND(AdjustmentDays*2,0)),
 AdjustmentReason nvarchar(500) NULL;
