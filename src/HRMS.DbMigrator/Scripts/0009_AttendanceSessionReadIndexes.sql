-- Cover scoped clock/history reads so they need not scan or look up other employees'
-- clustered session rows while retaining their own write locks. Existing unique
-- open-session enforcement and transaction/application locks remain unchanged.
CREATE INDEX IX_AttendanceSessions_EmployeeClock
ON attendance.AttendanceSessions(OrganizationId,EmployeeId,CheckOutAtUtc)
INCLUDE(AttendanceRecordId,CheckInAtUtc,Source,Version);

-- Extend the existing record access path rather than retain a redundant index.
CREATE INDEX IX_AttendanceSessions_Record
ON attendance.AttendanceSessions(OrganizationId,AttendanceRecordId,CheckInAtUtc)
INCLUDE(EmployeeId,CheckOutAtUtc,Source,Version)
WITH(DROP_EXISTING=ON);
