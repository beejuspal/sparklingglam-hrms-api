# History

Past scope decisions, moved out of `AGENTS.md` on 7 December 2026. Current rules live in `AGENTS.md` and `CLAUDE.md`; this file is history only. Phase notes stay in `docs/phase-*.md` and the workspace `docs/` folder.

## Timeline

- **Phases 1–4**: foundation, passwordless email OTP, people/organization, employee photos.
- **Phase 5 reverted, then Phase 6/8**: basic attendance (records stay Unclassified), corrections and approvals.
- **Office hours**: `Attendance:OfficeStartTime/OfficeEndTime` (09:00–17:00 organization-local) gate check-in; early checkout needs a reason and independent approval, and approval applies checkout at the stored request time. No repeat same-day check-in after checkout; break actions removed (history kept).
- **28 Nov 2026 – Phase 5 reauthorized**: effective shifts/assignments, explicit workweeks, holidays/special days/optional selections, BS dates, configurable year periods. 09:00–17:00 applies until a shift is assigned.
- **28 Nov 2026 – Phase 9 (leave accounting)**: policies, balances/ledger, accrual, period locks and leave email (migrations 0010/0011).
- **29 Nov 2026 – Phase 9 replaced**: a simple request/approve/reject flow (0012/0013). The accounting code was removed; its tables stayed. Rejected dates stay normal working dates; workday counts are advisory.
- **7 Dec 2026 – payroll and simplification** (branch `feature/payroll-and-simplify`):
  - one `EmailDeliveryWorker` loop replaces the separate OTP and leave workers (OTP keeps priority);
  - the org-wide exclusive leave `sp_getapplock` became a per-employee lock;
  - 0014 drops the unused 0010/0011 accounting tables when they are empty (keeps `[leave].Requests/History` when History has rows), adds leave types Casual/Sick/Bereavement with a 12-day HR-editable yearly entitlement, and a type on each request;
  - 0015 adds salary structures, SSF/tax settings by fiscal year, payroll runs with Draft → Submitted → Approved, period locking and payslips.

## Original AGENTS.md (to 29 November 2026)

Use .NET 10 Minimal APIs, direct DI feature services, Dapper, SQL Server and immutable DbUp SQL migrations. Follow vertical slices; slices own endpoint, DTOs, validation, business logic and parameterized SQL. Shared infrastructure exists only for real cross-cutting needs. API and worker deploy independently; the worker must not reference the API executable.

Prohibited: EF/EF Core, MediatR/custom mediators, CQRS infrastructure, unnecessary generic repositories, initial microservices, password flows, public registration, hardcoded secrets/business rates, token web storage, `SELECT *` and `NOLOCK` as a correctness shortcut.

Phase 9 (28 Nov) text: implement configurable leave policies, balances/ledger, maintenance, requests/approvals/reversal, private evidence and reliable dedicated leave email delivery. Apply new migrations only to Development at the user's request; do not update the test database or point synthetic integration fixtures at Development. No seeded leave amounts or inferred year boundaries.

29 Nov scope replacement text: Phase 9 is a simple leave request/approve/reject flow. Remove leave policies/revisions, eligibility configuration, balances/ledger, accrual/year processing and period locks from active code/UI. Managers review their current team; HR/admin review organization requests; no self-approval. Existing applied migrations/data remain untouched; use forward-only simple tables. Calendar workday counts are advisory and may be unknown when no schedule exists; do not block submission or guess weekends.

The retired agent skills (generic restatements of AGENTS.md) are kept under `docs/history/agent-skills/` for reference.
- **7 Dec 2026 – shared leave pool** (owner correction): the 12 days per year are one pool shared by all leave types, not 12 per type. Migration 0016 adds `[leave].Settings` (one `YearlyDays` per organization, default 12) and drops `[leave].Types.YearlyDays`. Balance = allowance − approved working days of any type; pending is shown separately and counts toward the over-balance check. Casual/Sick beyond the pool are refused; Bereavement is allowed with a warning. Endpoints: `GET/POST /api/v1/leave/allowance` replace `POST /types/{id}`; `/me/balances` returns one pool per fiscal year with `byType`.
- **7 Dec 2026 – payroll approvers** (owner decision): SuperAdmin and AdminHR can both approve payroll; Finance cannot. Migration 0017 grants `payroll.approve` to AdminHR and revokes affected sessions. The submitter still cannot approve their own run. `HRMS.Setup` bootstrap now grants the leave/salary/payroll permissions from 0014, 0015 and 0017, so a fresh database matches.
- **7 Dec 2026 – user management and cleanup**: SuperAdmin manages accounts at `/api/v1/users` (permission `users.manage`, migration 0018, also granted by `HRMS.Setup`). New accounts are administrator accounts (SuperAdmin/AdminHR/Finance) with no employee record; employee accounts still come from People and always keep the Employee role. Role/status changes revoke sessions and write `AuthenticationAuditLogs` (Outcome `by <actor>`; the create idempotency key is the CorrelationId). The last active SuperAdmin cannot be removed or deactivated, and nobody can remove their own SuperAdmin role or deactivate themselves. Migration 0019 drops the unused `[leave].History`/`[leave].Requests` (the 4 Development rows were exported to `.local/archive/`). The status endpoint reports the app version (`<Version>` in Directory.Build.props) instead of a phase number. Phase docs moved to `docs/history/`; current overview in `docs/how-it-works.md`.
- **7 Dec 2026 – payroll month timing** (owner decision): a draft can be created only up to the current BS month (organization time zone); a later month is refused with 409. A run can be submitted and approved only after its month's last day. Run responses carry `monthEnded`. No migration.
- **7 Dec 2026 – unpaid leave and check-out rule** (owner decisions): migration 0020 reactivates the `UL` type as Unpaid Leave (`[leave].Types.IsPaid = 0`): normal approval, outside the shared pool, never blocked by it, unpaid in payroll and recorded as `RunLines.UnpaidLeaveDays`. For payroll a past working day whose attendance is still Open (no check-out) counts as absent, with a warning pointing to attendance corrections; an open session today is not penalised. Absent-day rate stays basic ÷ BS month days. Late/overtime rules were proposed, not built.
