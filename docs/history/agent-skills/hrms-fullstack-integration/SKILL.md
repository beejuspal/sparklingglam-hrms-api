---
name: hrms-fullstack-integration
description: "Integrate an approved HRMS API contract with its independently versioned frontend."
---

# hrms-fullstack-integration

Read both repositories' instructions and confirm the endpoint status, JSON, authorization, errors and version compatibility. Identify nonconflicting file ownership before parallel edits. Keep histories independent; update the API contract artifact and consumer together without introducing an unreviewed breaking deployment. Verify credentials, safe errors, pagination and identity changes; CSRF/refresh must use the approved auth transport when implemented. Run producer/consumer focused tests and builds, then a real integration check when configured. Clearly distinguish mocked browser tests from backend/SQL evidence; stop at the current phase gate.

