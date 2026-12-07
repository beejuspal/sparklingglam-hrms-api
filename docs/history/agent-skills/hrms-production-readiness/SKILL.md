---
name: hrms-production-readiness
description: "Assess an HRMS release against configuration, security, migration and recovery evidence."
---

# hrms-production-readiness

Read repository instructions, the approved milestone and deployment runbooks. Check reproducible builds/locks, secrets, runtime versus migrator privileges, backward-compatible contracts/migrations, protected dashboards, health/queue metrics, dependency findings and restore/rollback evidence. Require actual test/build results and label unavailable environments. Report release blockers, owners and manual verification. A readiness review does not authorize deployment, Git mutations, destructive SQL or advancing beyond a phase gate.

