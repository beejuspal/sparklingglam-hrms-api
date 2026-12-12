# How the API works

One organization, Nepal time (Asia/Kathmandu), NPR, Bikram Sambat dates in the UI. Gregorian `yyyy-MM-dd` on the wire.

## Processes
- **HRMS.Api**: Minimal API under `/api/v1`. Each feature in `src/HRMS.Api/Features/<Feature>/` has endpoints, models and one service with Dapper SQL.
- **HRMS.Worker**: one `EmailDeliveryWorker` loop that sends sign-in codes first, then leave and attendance-correction emails, from SQL outbox tables. Correction and early-checkout email needs migration 0022: a new or revised request is mailed to SuperAdmin and Admin, and a decision is mailed to the employee.
- **HRMS.DbMigrator**: applies the numbered scripts in `src/HRMS.DbMigrator/Scripts/` (only when asked). The app never runs DDL.
- **HRMS.Setup**: operator CLI that creates the first SuperAdmin and the standard roles and permissions.

## Trying the API
In development, run the API and open https://localhost:7080/swagger. Sign in through the web app (https://localhost:5173) in the same browser first.

## Sign-in and access
- Passwordless: the user enters an email, the worker sends a code, the API sets secure HTTP-only cookies. There are no passwords and no public sign-up.
- Roles: SuperAdmin, AdminHR, Finance, Manager, Employee. Each role carries permissions; endpoints check permissions, not role names.
- Accounts: an employee gets an account when HR adds them (Employees). A SuperAdmin manages accounts on **Users**: creates administrator accounts (SuperAdmin, AdminHR or Finance) for non-employees, changes roles and deactivates accounts. Any role or status change signs that person out. A deactivated account is stored as `Blocked` in `auth.Users`: it cannot sign in, and editing the employee record does not undo it; only **Activate** on Users does. `Inactive` means the employee record itself is not active. Employee pages show "Sign-in deactivated" for Blocked accounts.

## Main flows
- **Attendance**: check in/out within office hours or the assigned shift (not on a weekly day off: check-in is refused and the day counts as present); early checkout needs approval; corrections go through approval. Self check-out is open from the end time until the end time plus `Attendance:CheckOutGraceMinutes` (60 minutes); check-in also closes then. A session not checked out by that deadline is closed as a missed check-out (`MissedCheckOutAtUtc`, record Completeness `MissedCheckOut`, 0 worked seconds), the day counts as absent and the next day can check in. The employee can send a Missing check-out correction; the server sets its check-out to the day's scheduled end time and approval completes the day. Marking is applied whenever that employee's attendance is read or written (current, history, clocking, corrections); payroll already counts any non-Complete day as absent.
- **Calendar**: shifts, workweeks, holidays and BS conversion decide working days.
- **Monthly summary** (`GET /api/v1/attendance/monthly-summary`): per employee and BS month, days worked, absences, paid, unpaid and pending leave, weekly offs, holidays and days without a shift, limited to what the caller's attendance permissions show.
- **Leave**: Casual, Sick and Bereavement share one yearly pool per BS fiscal year (default 12 working days, set by HR). Casual and Sick beyond the pool are refused; Bereavement is allowed with a warning. Unpaid Leave needs the same approval but does not use the pool and is never blocked by it. Only SuperAdmin and Admin approve or reject leave and attendance corrections (including early checkout), never their own. They can also cancel another person's approved leave with a reason, which returns the days to the balance, until payroll for those dates is approved. There are no per-employee approvers; Managers can view their team but not decide.
- **Payroll**: HR or Finance keeps salary structures (basic, allowances, deductions, SSF opt-in, optional CIT). Paid days: weekly offs, paid holidays, attended working days and approved paid leave. A working day without completed attendance (a check-in with no check-out counts as missing until an attendance correction is approved) or approved leave is absent and unpaid; approved unpaid leave is unpaid and listed separately. Basic and allowances are prorated by paid days over the BS month days. A monthly run is Draft → Submitted → Approved (SuperAdmin or AdminHR, not the submitter) or sent back. A draft can be made for the current or an earlier BS month, never a later one; submit and approve are allowed only after the month has ended, and a draft calculated before then must be recalculated before Submit. SSF is 11% employee and 20% employer of earned basic; TDS uses the tax slab table (empty now, so TDS = 0). Approval locks that month's leave and attendance-correction approvals, and employees then see their payslips.

## Rules that hold everywhere
- Every query is scoped to the organization from server config. Money is `decimal`. Edits check a version (rowversion); retryable creates take an idempotency key.
- Errors are ProblemDetails with a stable code (403, 404, 409).
- Secrets live in .NET User Secrets; nothing secret, no OTPs, tokens or salary values are logged.

History of how this was built: [docs/history.md](history.md) and [docs/history/](history/).
