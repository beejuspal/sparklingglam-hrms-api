---
name: hrms-code-review
description: "Review an HRMS diff for correctness, concurrency, scope and maintainability."
---

# hrms-code-review

Read repository instructions and the actual diff, including added files and contracts. Prioritize demonstrated bugs, permission/resource scope errors, transaction gaps and regressions over style preferences. Trace failure/cancellation/retry behavior and check test evidence. Report actionable findings with file/line and a concrete scenario; state unverified behavior honestly. Do not change files or approve a commit/push merely because review is clean. Keep requested milestone boundaries and independent repositories intact.

