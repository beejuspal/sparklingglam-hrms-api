---
name: hrms-backend-feature
description: "Implement an HRMS backend vertical slice within the approved milestone."
---

# hrms-backend-feature

Read repository AGENTS.md and the feature's existing service/SQL/tests. Define the route, typed request/response, validator, permission and organization/resource scope before editing. Use a Minimal API calling a DI service directly; keep parameterized Dapper SQL visible in the slice. Document the transaction, constraints, rowversion and idempotency behavior for competing requests. Integrate only the approved contract and update focused xUnit tests. Run affected tests, solution build and formatting; report actual results, migration needs and manual checks. Do not add mediator/CQRS/repository layers or later-phase features.

