---
name: hrms-database-performance
description: "Review HRMS SQL Server query performance using measured evidence."
---

# hrms-database-performance

Read the feature's SQL, parameter types, expected cardinality and current indexes. Review pagination stability, organization-leading predicates, query count, plans and measured duration/IO using an approved development/test connection. Do not use NOLOCK, remove authorization filters or add speculative indexes to conceal correctness problems. Propose the smallest measured change and consider write/storage costs and deployment locking. Add an immutable migration if needed, compare before/after under representative data and document limits. No production inspection or destructive data changes are authorized by this skill.

