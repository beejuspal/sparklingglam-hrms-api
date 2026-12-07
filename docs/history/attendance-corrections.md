# Attendance corrections and approvals

The user changed the delivery order to basic attendance followed by corrections/approvals, with Phase 5 reverted. This feature corrects the raw attendance described in [basic attendance](basic-attendance.md). It does not calculate lateness, absence, holidays, paid time, overtime or payroll effects.

## What, why and how

An employee submits proposed timestamps with a reason. Submission preserves the current attendance and its rowversions; only approval changes attendance. The assigned reviewer sees the original snapshot, proposal and request history before deciding. This separates a requested change from an accepted attendance fact.

The implementation uses .NET 10 Minimal APIs, direct feature-service calls and parameterized Dapper SQL. `AttendanceGate` serializes attendance operations and corrections for the same organization/employee. Approval compares both the daily record and target session rowversions, validates overlap and break boundaries again, and commits the attendance change, request decision and audit history in one transaction. A competing decision cannot create a second effect.

Immutable migration `0006_AttendanceCorrections.sql` adds requests and append-only history, scoped employee/resource foreign keys and a filtered unique index for open issues. It also grants the explicit correction permissions to the system roles and revokes sessions affected by changed grants. No financial permission is granted. Migration 0005 supplies the basic attendance tables; applied migrations must not be edited.

## Policy and dates

The approved public API configuration is:

```json
"AttendanceCorrections": {
  "WindowDays": 7,
  "MaximumSessionHours": 24
}
```

These are configurable policy values, not frontend constants or secrets. `GET /api/v1/attendance-corrections/policy` returns `{windowDays,maximumSessionHours}` for an authorized correction user. Invalid/missing policy configuration fails closed for correction submission/approval instead of disabling authentication startup.

The **seven-day limit applies to employee submission and revision**, using the organization's local date. Day seven is included; future working dates are rejected. An approver may decide a timely submitted closed-session proposal after day seven. Approval still rechecks chronology, current snapshots, authorization and the configured session-duration limit.

`workingDate` is a Gregorian ISO date (`yyyy-MM-dd`). Proposed instants must include `Z` or an explicit offset; an unqualified local datetime is rejected. The proposed check-in's organization-local date must equal `workingDate`. Checkout may cross midnight, provided the complete elapsed UTC duration is at most the configured maximum. Future timestamps are rejected.

## Contracts

All routes below are under `/api/v1/attendance-corrections`. They require HTTPS and a valid live session. POST requests also require an allowed Origin and the identity-matched `X-CSRF-TOKEN`. Responses are not cached. The server supplies organization and employee ownership; clients cannot submit either as authoritative identity.

| Route | Request and behavior |
| --- | --- |
| GET `/policy` | Reads the configured deadline and duration bound. Requires create, approve or manage permission. |
| GET root | Query `scope=own\|assigned\|all`, optional status, page and pageSize (1–100). Returns `{items,total,page,pageSize}`. Own requires create and a linked employee; assigned requires approve; all requires correction manage. |
| GET `/{id}` | Returns `{request,history,originalValuesJson}` to the owner, assigned reviewer or correction manager. Other organization/unrelated requests are concealed with 404. |
| POST root | `{workingDate,sessionId?,type,requestedInUtc?,requestedOutUtc?,reason}`. Resolves the effective approver assignment and returns the Pending request. Attendance is unchanged. |
| POST `/{id}/revise` | `{version,reason,requestedInUtc?,requestedOutUtc?}`. Owner-only, for Pending/MoreInformationRequired requests. Revalidates the proposal and refreshes the attendance snapshot; increments revision and returns Pending. |
| POST `/{id}/cancel` | `{version,remarks?}`. Owner-only cancellation of an open request. Preserves attendance and history. |
| POST `/{id}/approve` | `{version,remarks?}`. Assigned eligible reviewer only. Applies one validated attendance effect and records Approved. |
| POST `/{id}/reject` | `{version,remarks}`. Required reason, no attendance change. |
| POST `/{id}/more-information` | `{version,remarks}`. Required explanation; preserves the open issue and attendance. The owner must revise before another decision. |
| POST `/{id}/reassign` | `{version,approverUserId,remarks}`. Explicit correction-manager permission and required explanation. Delegates to an eligible authorized reviewer other than the employee; records the change. |

Action responses are HTTP 200 with the updated request item. Every state-changing action after creation requires the base64 SQL rowversion returned in `version`. Stale edits and competing decisions return 409 and require a reload. An identical terminal approval/rejection replay from the same assigned actor, with the original version and identical remarks, returns its recorded result without another attendance/history effect.

Request items include IDs, working date/type, proposed timestamps, reason/status, assigned reviewer, delegation flag, version/revision, creation/decision metadata and applied session ID. Detail history contains actor/action/time and authorized before/after JSON snapshots. Snapshot timestamps are explicitly UTC. Approval snapshots include break boundaries, including an open break ended at an approved checkout.

## Correction types

| Type | Required target/proposal |
| --- | --- |
| MissingFullDay | No existing session ID; both timestamps required. A date already containing sessions must be corrected by targeting the relevant session instead. |
| MissingCheckIn | No existing session ID; requested check-in required. May propose a closed session or a valid current open session. |
| MissingCheckOut | Existing open session ID and requested checkout required. |
| IncorrectCheckIn | Existing session ID and requested check-in required. |
| IncorrectCheckOut | Existing session ID and requested checkout required. |
| TechnicalIssue / Other | Existing session edit or a new session, with enough timestamps to form a valid proposal. A reason alone cannot change attendance. |

Existing session working dates remain fixed. Corrections cannot move a session into another employee/date, overlap another session, create a second open session, or put an existing break outside the proposed interval. Closing a session with an open break ends that break at the approved checkout; it does not discard the break. Records remain `Unclassified` because schedule-dependent interpretation is deferred.

## Authorization and reassignment

The submission approver is resolved from the Phase 4 `AttendanceCorrection` assignment covering the requested working date. The approver must be active, employment-eligible where linked, and hold `attendance.correction.approve`. Self-approval is prohibited even when the employee has HR or manager permissions.

For a new decision, an ordinary template-based request must still match its effective assignment. If the template changes or its reviewer becomes unavailable, HR can explicitly reassign the request using `attendance.correction.manage`. This creates an audited request-specific delegation; it does not silently change the employee's general approval assignments. A delegated reviewer must still be eligible and authorized when deciding.

The all-request management inbox is a distinct permission. Permission to read raw attendance for an organization does not automatically grant access to correction reasons or request management. There is no role-based bypass of assignment or self-approval rules.

An authenticated eligible approver may approve a historical request after its subject employee is offboarded, provided the working date is within the employee's employment interval and the current attendance/snapshot checks pass. Offboarding blocks new employee self-service through the existing live session checks; historical facts are retained.

## Manual verification

1. Start the API and OTP worker with their normal Development launch profiles/User Secrets. Sign in separately as an active linked employee and an authorized reviewer. Configure a Phase 4 attendance-correction approver assignment covering the date to be corrected.
2. Record or identify attendance, then submit a correction with explicit-offset timestamps and a reason. Confirm the attendance itself is unchanged and the owner/assigned inboxes show the request.
3. Open the request as the reviewer and compare original/proposed values. Request more information, revise as the employee, and verify the revision/history and fresh rowversion.
4. Change the underlying attendance after submission. Approval must return a conflict until the employee reviews/revises the proposal against the current snapshot.
5. Approve a valid request and verify the raw session, daily record version, source and before/after history. Replay the identical approval: no second session/history effect should appear. Try a competing rejection from a stale tab: expect a conflict.
6. Try self-approval, another organization's request, another employee's cancellation and an unrelated reviewer's decision. They must remain denied. HR can explicitly delegate to an eligible replacement, with a reason, and the previous reviewer can no longer decide.
7. Check an overlapping proposal, an existing break outside the new window, missing timezone offsets, future timestamps, a submission older than seven local days and a session longer than 24 hours. Expect validation/conflict responses without attendance changes.
8. Cancel an open request and verify its attendance remains unchanged and history remains available. Confirm a previously timely submitted closed-session request can still be approved after the submission deadline.

## Verification evidence and remaining limits

The focused API/integration-project builds completed with zero warnings/errors. The parent executed the nine correction SQL integration facts successfully and applied/replayed migration 0006 in the dedicated test database. These cover no-effect submission, idempotent approval, competing decisions, self/foreign-organization denial, stale snapshots and revision, overlap/break/deadline/duration validation, audited delegation, cancellation/open-issue uniqueness, post-deadline/offboarding approval and database employee-lineage constraints. The workspace report records broader verification; this guide does not claim a separate production or live browser run.

Phase 7 notifications remain deferred: persisted request/inbox/history state is available, but this feature does not claim correction notification emails, push messages or delivery retries. The dedicated sign-in OTP worker remains separate.

An open-session proposal may age beyond the configured maximum before approval; it then needs a valid completed window. Revisions still obey the submission deadline, so a request needing more information after day seven cannot be revised under the present policy. It can be rejected/cancelled; exceptional late submission or deadline overrides need an explicit future business decision. Historical session-date moves, attachments, payroll locking/adjustments, schedule-based classifications and broader retention are also outside this delivery. No payroll tables or fictional payroll-lock checks were introduced.


## Office-hour early-checkout authorization

The user added EarlyCheckOut after the initial Phase 6/8 delivery. Additive migration 0007 expands the request type constraint; prior migrations stay immutable. Submit today’s open session, working date and mandatory reason, without proposed timestamps. Existing eligible AttendanceCorrection approver assignments, no-self-approval, more-information, rejection, cancellation, delegation and rowversion protections apply. The server stores RequestedOutUtc at request submission (and replaces it on an employee revision). Approval applies that timestamp, records AppliedSessionId and closes attendance atomically with the decision/audit. No second checkout click is needed. Pending/rejected/cancelled requests do not close attendance. Changed original records block approval until an audited revision refreshes the proposal. Older pending requests without a departure timestamp must go through more-information and revision before approval. Unlike historical corrections, early-checkout requests/approvals must concern today’s active employee/open session.
