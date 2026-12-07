# Simple leave workflow

`/api/v1/leave` provides an authenticated date preview, employee request/list/detail, scoped approve/reject, pending cancellation, private optional evidence, approved-date projection and HR delivery status/retry. The server derives identity and calculates dates. Managers review their current team; HR/admin review organization requests; self-approval is forbidden.

Requests use BS entry through the shared calendar converter and canonical AD dates on the wire. Unconfigured schedules leave the working-day count unknown without blocking submission. Rejected dates follow normal attendance; there is no automatic absence, unpaid classification or payroll deduction.

Policy/eligibility/balance/ledger/accrual/year/period-lock APIs and accounting jobs have been retired. Applied 0010/0011 remain immutable; the new simple workflow uses forward migrations 0012/0013 and preserves old data. Database changes target Development only under the user's instruction.

See [implementation](../../../docs/history/phase-9/implementation-notes.md) and the Phase 9 verification/manual checklist. API and worker continue to use existing User Secrets. Never put SMTP credentials in source. Keep the worker running for OTP and leave email delivery.
