---
name: hrms-test-generation
description: "Add meaningful HRMS behavior and invariant tests for a specified change."
---

# hrms-test-generation

Derive cases from the requirement and observed code rather than mirroring implementation. Backend SQL races need the dedicated configured SQL Server test database and real migrations; never substitute development DB. Frontend interactions use RTL/MSW, with browser tests for actual cookie/tab behavior as applicable. Use deterministic clocks/barriers where needed and assert persisted outcomes as well as HTTP results. Run focused tests, then affected verification; report failures/skips and required configuration explicitly. Never print secrets or perform destructive database cleanup without authorization.

