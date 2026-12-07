---
name: hrms-security-review
description: "Review HRMS authorization, session, data and input boundaries with evidence."
---

# hrms-security-review

Read current milestone and implemented endpoints before reviewing. Trace own/team/all and organization scope from request to SQL; inspect CSRF, cookie transport, online revocation, OTP/refresh transactions and logging only where implemented. Examine upload/download/export ownership and confidentiality. Test a realistic unauthorized request or race where feasible; do not weaken controls or implement later-phase authentication. Report actionable findings by severity with file/line, exploit precondition and a minimal correction. Distinguish proposed controls from tested controls; this skill does not authorize production access or external messages.

