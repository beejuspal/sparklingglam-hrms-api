---
name: hrms-sql-migration
description: "Develop and verify a versioned DbUp SQL Server migration for HRMS."
---

# hrms-sql-migration

Inspect existing immutable scripts and the logical schema before assigning the next filename. Identify upgrade/backfill, scoped FKs, unique/check constraints, indexes, rowversion and runtime grants. Do not edit applied scripts or create a database automatically. Explain locking and rollback/forward-repair implications. Validate plan/resources without executing SQL first; apply only to an explicitly authorized existing development/test target with migration credentials. Verify clean apply, rerun via journal and upgrade behavior. Never run destructive cleanup or target a system/production database under this skill's authority.

