# Basic attendance — Phase 6

The user requested basic attendance before shift and holiday configuration, followed by corrections and approvals. This feature records check-in/out and history. Shift/calendar-dependent late, absent, holiday and overtime calculations remain deferred. Records deliberately have `classification: "Unclassified"`; a complete session is not a declaration of presence, payable work or payroll eligibility.

## What, why and how

The API derives the employee from the authenticated user, events from the server's UTC clock, and the working date from the organization's configured timezone. Clients cannot choose another employee or supply authoritative timestamps. The record snapshots that timezone. A session crossing local midnight remains attached to its original check-in working date; the next check-in can create the next day's record.

Dapper statements and explicit transactions record session changes, the parent rowversion, attendance audit and idempotent response together. All attendance changes and correction effects share the same organization/employee application lock. History and current-state reads acquire that gate before reading records and sessions, preventing inconsistent aggregates and opposing read/write lock orders. SQL filtered unique indexes independently prevent multiple open sessions for one employee and multiple open breaks for one session.

Office hours are configured in API appsettings.json under Attendance: OfficeStartTime=09:00 and OfficeEndTime=17:00. HH:mm values use the organization timezone (Asia/Kathmandu locally); start must precede end on the same day. Check-in is allowed from the start time. Direct clock checkout is allowed at/after the office end of the session working date. Before office end the enabled UI button opens a reasoned EarlyCheckOut request; approval closes the unchanged session at the server-captured request submission time. Another self-service check-in on a date with recorded sessions is forbidden after checkout. No attendance is deleted; pre-existing multi-session/break history remains readable. A long-open raw session can still be closed after its original office end. Corrections retain the seven-day submission deadline and 24-hour session validation cap.

`workedSeconds` is elapsed session time minus recorded break time; `breakSeconds` is recorded break time. Open intervals use the current server time when read. Neither total assigns paid/unpaid status, calculates salary or applies overtime. Event times are returned as explicit UTC timestamps, while working dates use canonical Gregorian `yyyy-MM-dd`. Phase 5 calendar/BS conversion code has been reverted.

## API contracts

All routes below use `/api/v1/attendance`, HTTPS, credentialed secure-cookie authentication and live session/permission checks. Unsafe routes require the approved Origin, `X-CSRF-TOKEN` paired with the antiforgery cookie, JSON content type, and a nonempty GUID in `Idempotency-Key`.

| Method and route | Request and result |
| --- | --- |
| GET `/current` | Own current state: `{record,openSessionId,canCheckIn,canCheckOut,officeStartTime,officeEndTime,earlyCheckoutRequest}`. An open session from a previous working date is returned until closed. With no open session, the record is today's record or null. |
| GET `/me?from=YYYY-MM-DD&to=YYYY-MM-DD&page=1&pageSize=20` | Own paginated working-date history. Omitting both dates selects today and the previous six dates in the organization timezone; providing only one date is invalid. Dates are inclusive, range difference is at most 366 days, and page size is 1–100. |
| GET `/employees/{id}?from=...&to=...&page=...&pageSize=...` | Employee history subject to own/current direct-team/all permissions. Unauthorized or out-of-organization employee IDs are concealed with 404. |
| POST `/check-in` | Body `{}`. Starts the first session for today from office start time using the server clock and returns the attendance record. |
| POST `/check-out` | Body `{}`. Closes the open session directly at/after office end. Before office end, submit an EarlyCheckOut correction proposal instead; approval applies its server-captured departure time. Returns the record. |

History returns `{items,total,page,pageSize,from,to,employee}` ordered by working date descending and ID. Each record contains `id`, `employeeId`, `workingDate`, `timeZoneId`, `classification`, `completeness`, `workedSeconds`, `breakSeconds`, `version` and `sessions`. A session contains `id`, `checkInAtUtc`, `checkOutAtUtc`, `source`, `version` and `breaks`; each break contains `id`, `startAtUtc` and `endAtUtc`. Completeness is Open or Complete. Normal session source is SelfService; an approved correction records Correction. Returned versions are base64 SQL rowversions.

`attendance.write.own` authorizes only the linked employee's own mutations. `attendance.read.own` permits own reads, `attendance.read.team` permits current effective direct-report histories, and `attendance.read.all` permits organization-wide histories. A role or employee ID in client state grants no access. Non-employee administrator accounts cannot clock attendance for someone else. Current account, organization and employment eligibility are rechecked before mutation; inactive/offboarded employees cannot bypass revocation with an old browser session.

Generate a new idempotency key for each intended action and retain it when retrying that action. An identical key/action replays its originally committed response without another session or audit effect. Reusing the key for another action returns 409. Replays return the original response snapshot; GET `/current` supplies the latest state. Nonempty mutation bodies are rejected, including attempted client timestamp or employee overrides. Invalid state or concurrency conflicts are returned as safe ProblemDetails; never interpret them as a successful clock event.

## Local operation

The API and dedicated email worker use the existing shared Development User Secrets. No environment-loader script is required for ordinary startup:

```powershell
# Backend repository, separate terminals:
dotnet run --project src/HRMS.Api
dotnet run --project src/HRMS.Worker
```

Start the frontend with `npm run dev` from the independent web repository. The worker must remain running for sign-in OTP delivery; the API queues mail but does not send it itself. Credentials and OTPs must never be copied into chat, logs or public Vite variables.

Additive migration `0007_EarlyCheckoutApproval.sql` extends correction types without altering applied 0001–0006 scripts. Migration `0005_BasicAttendance.sql` creates the attendance tables and minimal permission expansion. It has been applied and replayed in the dedicated test database and is immutable. DbUp alone applies migrations; API/worker startup creates no database and runs no DDL. The parent verification run passed all nine focused attendance SQL facts, including duplicate races, server clock/break totals, checkout policy, midnight behavior, idempotency, CSRF, scope and concurrent history/checkout. Broader phase results belong to the workspace verification report, not this focused guide.

## Manual verification (current office-hour rules)

1. Sign in with an active linked employee. Verify that a non-employee administrator can review permitted history but cannot check in as another employee.
2. Check in, then repeat/retry the same request key. Confirm one open session. A genuinely separate second check-in must fail.
3. Before 09:00, verify Check in is disabled and a direct API attempt returns 409. At 09:00 it becomes available; use Refresh attendance if needed (automatic polling is every 30 seconds).
4. Before 17:00, Check out is enabled and opens a reason modal. Submit to the assigned approver and confirm attendance stays open while Pending. On approval, refresh attendance: it must be Complete with checkout at the original request submission time, and no repeat check-in allowed. After 17:00 the same button records normal checkout without a modal. Removed break routes remain 404; historical rows remain intact.
5. Exercise date filters and pagination. Verify an employee cannot see a peer's history, an assigned manager sees current direct reports, and an explicit all-reader cannot read another organization's employee ID.
6. Deactivate the employee through authorized HR access while they are signed in. Further attendance writes and refresh must fail. Existing raw attendance remains available to authorized readers.
7. Submit a correction and review the original/requested values with the assigned approver using the separate correction guide. Changes must not alter raw attendance until an authorized approval commits.

Offboarding does not fabricate a checkout timestamp. If an employee is offboarded with an open session, that historical open session remains recorded and the disabled employee cannot close it through self-service. Close known sessions before offboarding where possible; an already submitted eligible correction can be processed by the assigned approver subject to its deadline and current snapshot. There is no hidden administrator clock-as-employee endpoint, nor a destructive cleanup/reset procedure.

History employee identity contains id, employeeCode, fullName, workEmail and status, selected under the same organization/employee scope and transaction as the history. It is returned even when no attendance exists. No phone, emergency-contact or financial fields are exposed by this summary.

The current-state earlyCheckoutRequest field contains the latest early request id/status/reason/requestedOutUtc for an open session, or null. It lets the modal show a Pending/MoreInformationRequired request without another submission. canCheckOut means direct normal clock checkout is permitted, not whether the UI button is visible/enabled.
