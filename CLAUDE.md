# employee-hrms-api

.NET 10 (SDK pinned in `global.json`) Minimal API backend for SparklingGlam HRMS. SQL Server + Dapper + DbUp. Windows dev machine.
`AGENTS.md` holds the same current rules for other agents; the dated scope log is in `docs/history.md`.

## Commands (run from this folder, PowerShell)
```powershell
dotnet restore HRMS.slnx
dotnet build HRMS.slnx --no-restore
dotnet test HRMS.slnx --no-build                       # SQL tests skip without a configured test DB
dotnet test HRMS.slnx --no-build --filter "FullyQualifiedName~SimpleLeaveRulesTests"   # one class
dotnet format HRMS.slnx --verify-no-changes --no-restore
dotnet run --project src/HRMS.Api                      # https://localhost:7080, profile "https"
dotnet run --project src/HRMS.Worker                   # needed for OTP and leave emails
dotnet run --project src/HRMS.DbMigrator -- --plan     # list embedded scripts
dotnet run --project src/HRMS.DbMigrator -- --apply    # only when the user asks
```
SQL integration tests need `. .\scripts\Use-LocalAuthentication.ps1 -Database Tests` first. A skipped SQL test is not a pass; say so.

## Layout
- `src/HRMS.Api/Features/<Feature>/` — vertical slices: endpoints (`MapGroup` under `/api/v1`), models, a DI service with inline parameterized Dapper SQL. Features: Authentication, People, Attendance, AttendanceCorrections, Scheduling (shifts, workweeks, holidays, BS calendar), Calendar, Leave (types, balances, request/approve), Payroll (salary structures, runs, payslips), Users (SuperAdmin account management), EmployeePhotos, System.
- `src/HRMS.Infrastructure/` — shared code used by API and Worker: SQL connection factory, auth crypto/options, SMTP senders, outboxes, `sp_getapplock` gates (per-employee leave, payroll period lock), BS calendar (NepDate), payroll calculator and BS fiscal year.
- `src/HRMS.Worker/` — one `EmailDeliveryWorker` loop for OTP and leave email outboxes (OTP first). Must not reference HRMS.Api.
- `src/HRMS.DbMigrator/Scripts/NNNN_*.sql` — DbUp migrations, embedded. The migrator is the only thing that runs DDL.
- `src/HRMS.Setup/` — local operator CLI (bootstrap admin, set eligibility).
- `tests/` — UnitTests, IntegrationTests (real SQL Server), ArchitectureTests (dependency rules).

## Conventions
- No EF Core, MediatR, CQRS, generic repositories, `SELECT *` or `NOLOCK`. Endpoint calls its feature service directly.
- Every query is scoped by `OrganizationId` from server config, never from the client. Employee identity and clock come from the server.
- Money is `decimal`. Events are UTC `datetime2`. Business dates are `date`; UI shows BS dates.
- Mutations: explicit short transactions, rowversion checks (`If-Match`-style version strings), idempotency keys on retryable creates, history/audit rows in the same transaction.
- Errors: ProblemDetails with a stable code. 403 forbidden, 404 missing or concealed, 409 conflict.
- Never log secrets, OTPs, tokens, connection strings or salary values.
- Migrations are immutable once applied. Add a new numbered script; never edit an old one. 0014 drops the unused 0010/0011 leave-accounting tables only when they are empty; 0019 drops the last two ([leave].History, [leave].Requests). 0020 adds `[leave].Types.IsPaid` (Unpaid Leave) and `payroll.RunLines.UnpaidLeaveDays`. 0021 adds `attendance.AttendanceSessions.MissedCheckOutAtUtc` (missed check-out = absent). 0022 adds the correction email queue. 0023 adds PAN, SSF and bank columns on `people.Employees` and the payslip email queue (`notify.PayslipEmailOutbox`, queued when a payroll run is approved). 0024 adds `org.Organizations.GoLiveDate` (earlier days are not counted in summaries or payroll; `/api/v1/payroll/go-live`) and `payroll.RunLines.AdjustmentDays/AdjustmentReason` (HR paid-days adjustment on a draft line, kept through recalculation).
- Config: public settings in `src/HRMS.Api/appsettings.json`; secrets in .NET User Secrets shared by API and Worker. Never print User Secrets.

## Database
SQL Server instance `DESKTOP-TRTIUPB`, databases `SparklingGlamHrms_Development` and `SparklingGlamHrms_Tests`. Apply migrations to Development only when asked; never point tests at Development; never drop or reset data.

## Current scope (Dec 2026)
Done: passwordless email OTP auth, people/org, attendance with office-hour gating and early-checkout approval, corrections, shifts/holidays/BS calendar, leave requests with email, leave types (Casual/Sick/Bereavement) sharing one yearly pool plus Unpaid Leave outside the pool (migration 0020) of 12 working days per BS fiscal year (HR-editable, `[leave].Settings`) (Bereavement warns instead of blocking), salary structures (SSF opt-in, optional CIT), monthly payroll runs (draft up to the current BS month; Draft → Submitted → Approved by SuperAdmin or AdminHR, never the submitter, only after the month ends; Finance prepares but cannot approve; optional festival allowance; SSF 11%/20% of basic; TDS from configurable slabs, currently none so TDS = 0), payslips. An approved payroll month locks leave and correction approvals for its dates.
Payroll limitations: the salary revision effective at month end applies to the whole month; tax projection is month × 12; the 1/3-of-income retirement limit is not modelled.
SuperAdmin user management (users.manage, migration 0018): create administrator accounts, change roles, activate/deactivate; every change revokes that user's sessions; the last active SuperAdmin cannot be removed.
Deployment: a push to `main` runs `.github/workflows/main_sparklingglam-hrms-api.yml`, which deploys to the production Azure App Service. Steps and settings in `docs/deployment.md`. Migrations are applied by hand first.
Also built: CSV export of a payroll run (`GET /api/v1/payroll/runs/{id}/export`, bank and tax details included), a SuperAdmin activity log (`GET /api/v1/audit`, no amounts or reasons), and payslip-ready emails (no amounts) sent by the Worker.
Not built: notifications inbox, reports. Ask before starting a new phase.
