# Phase 5 — Scheduling and calendars

Authenticated routes under `/api/v1/scheduling` manage shifts/revisions, employee assignments, holidays, special working days, explicit Fiscal/Leave periods and own optional selections. `/api/v1/calendar/metadata` and `/convert` provide strict BS/AD date conversion. Server authorization, organization scope, transaction gates, rowversions and audits apply to changes.

Shift revisions are append-only; effective interval end dates are exclusive. No universal weekend or year boundary is seeded. Department and work-location holiday restrictions are combined. Special working day overrides mandatory/selected optional holiday, then the explicit shift workweek. Conflicting paid status requires HR resolution. Optional selection requires an assigned quota and explicit Leave period.

New attendance captures the effective UTC window. Existing records are not backfilled; unassigned employees retain configured office hours. Overnight work and corrections use the captured working date. Grace/full/half-day/overtime policy fields are stored configuration, with classification/payroll calculations deferred.

See [implementation](../../../docs/history/phase-5/implementation-notes.md), [actual checks and manual gate](../../../docs/history/phase-5/verification.md) and [calendar package provenance/license](../../src/HRMS.Infrastructure/Scheduling/README.md). 0008 is applied in both databases; the subsequent attendance index fix 0009 is applied only in Development under the user's direction. Full post-fix HTTP/SQL regression remains pending; Development rollback-only concurrency verification passed. Applied scripts are immutable. Permission changes require signing in again. Do not proceed beyond the Phase 5 manual gate or commit/push without approval.
