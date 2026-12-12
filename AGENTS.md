# Backend engineering instructions

Current rules only. Past scope decisions are in `docs/history.md`; `CLAUDE.md` has commands and layout.

## Architecture
- .NET 10 Minimal API, vertical slices under `src/HRMS.Api/Features/<Feature>/`: endpoints, models, validation and a DI service with inline parameterized Dapper SQL. The endpoint calls its service directly.
- Shared code lives in `src/HRMS.Infrastructure` only for real cross-cutting needs (SQL, auth crypto, SMTP, outboxes, `sp_getapplock` gates, BS calendar, payroll calculator).
- One worker (`HRMS.Worker`, `EmailDeliveryWorker`) sends OTP and leave emails; OTP always first. The worker must not reference HRMS.Api.
- Prohibited: EF/EF Core, MediatR, CQRS infrastructure, generic repositories, microservices, password flows, public registration, hardcoded secrets or tax/SSF rates, `SELECT *`, `NOLOCK`.

## Current features
Passwordless email OTP auth; people/org; attendance with office-hour gating and approved early checkout; corrections; shifts, workweeks, holidays, BS calendar; leave requests with types (Casual, Sick, Bereavement), one shared yearly leave pool per BS fiscal year (default 12 days, HR-editable) with used-by-type breakdown; salary structures; monthly payroll runs (Draft → Submitted → Approved/Rejected) with SSF opt-in, optional CIT, optional festival allowance and slab-based TDS; payslips; SuperAdmin user management (create administrator accounts, roles, activate/deactivate).

## Rules
- Scope every query by the server-configured `OrganizationId`. Employee identity and clock come from the server.
- Money is `decimal`; events UTC `datetime2`; business dates `date`; UI shows BS.
- Mutations use short explicit transactions, rowversion checks, idempotency on retryable creates and history rows in the same transaction.
- Only SuperAdmin and AdminHR decide leave, corrections and early checkout; there are no per-employee approvers (the approver assignment table is unused).
- No self-approval: leave, corrections, early checkout and payroll (approver ≠ submitter). Payroll approvers: SuperAdmin and AdminHR (`payroll.approve`); Finance has `salary.manage` only. No one edits their own salary.
- An approved payroll month blocks leave and correction approvals for its dates.
- ProblemDetails with stable codes: 403 forbidden, 404 missing/concealed, 409 conflict.
- Never log secrets, OTPs, tokens, connection strings or salary values. Never print User Secrets.
- Secure cookies, antiforgery, Origin checks, live session/permission checks and refresh-reuse detection stay on. OTP requests stay generic (no account enumeration).

## Database
- SQL Server `DESKTOP-TRTIUPB`: `SparklingGlamHrms_Development` and `SparklingGlamHrms_Tests`. The app never creates databases.
- Only the migrator runs DDL. Migrations are immutable once applied; add a new numbered script.
- Apply migrations to Development only when the user asks. Integration tests use the Tests database only; never Development.
- No destructive SQL, drops or resets without explicit approval.

## Verification
```powershell
dotnet build HRMS.slnx --no-restore
dotnet test HRMS.slnx --no-build
dotnet format HRMS.slnx --verify-no-changes --no-restore
```
Report skipped SQL tests as skipped, not passed. Done means: requirements met, tests/build/format pass, limitations reported.

## Git
Independent history from the frontend. Feature branches. Do not commit, push, merge, deploy or create databases without the user's OK. API contract changes need matching frontend changes.
