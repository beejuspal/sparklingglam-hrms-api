# SparklingGlam HRMS API

.NET 10 Minimal API for SparklingGlam HRMS: passwordless email OTP auth, people/org, attendance with office-hour gating and corrections, shifts/workweeks/holidays/BS calendar, leave requests with types (Casual, Sick, Bereavement) sharing one yearly pool of 12 working days per BS fiscal year, salary structures, monthly payroll runs (Draft → Submitted → Approved by SuperAdmin or AdminHR, never the person who submitted it) with SSF opt-in, optional CIT, optional festival allowance and slab-based TDS, and payslips. An approved payroll month locks leave and attendance-correction approvals for its dates. This Git history is independent from employee-hrms-web. How it works: [docs/how-it-works.md](docs/how-it-works.md). Past phase guides: [docs/history/](docs/history/); scope log: [docs/history.md](docs/history.md).

## What why and how

- Minimal API endpoints are individual authentication slices calling a DI feature service directly. Dapper SQL and explicit transactions make challenge consumption, rate budgets, refresh rotation, revocation and audit effects visible.
- SQL Server serializes competing OTP operations by identity. Synthetic challenges give unknown/inactive addresses the same public flow without sending mail or issuing sessions. Reaching the code screen acknowledges a request; a valid code is required to authenticate.
- JWT access tokens and opaque refresh tokens appear only in Secure, HttpOnly, SameSite=Lax, host-only cookies. Every authenticated request checks the current user/session/security version and loads current grants from SQL.
- One worker (`EmailDeliveryWorker`) claims encrypted OTP and leave email outbox rows with leases and bounded SMTP retries; OTP is always sent first. SMTP uses required TLS outside explicitly enabled development loopback capture.
- The local operator tool provisions the initial administrator and audits eligibility changes. Public registration and user passwords do not exist. The initial administrator has organization/access/audit grants; salary/payroll permissions are not implicitly assigned.
- No EF, MediatR, CQRS infrastructure, custom mediator or generic repository is used. Hangfire business jobs and an additional background-work library arrive only when needed by consuming features.

## Local configuration

Use SDK 10.0.403, the existing SQL Server DESKTOP-TRTIUPB, and the already provisioned SparklingGlamHrms_Development / SparklingGlamHrms_Tests databases. See [SQL setup](docs/local-sql-server.md) for reproducible isolated connection configuration.

Public SMTP settings live in src/HRMS.Api/appsettings.json: Gmail host smtp.gmail.com, port 587, sender hamroappinfo@gmail.com and required STARTTLS. Username/password are absent from that file. API and worker share the development UserSecretsId so the worker can read the same credentials. The worker copies the public API settings into its own output; it does not reference the API executable.

From this repository, save SMTP credentials privately:

~~~powershell
.\scripts\Set-LocalSmtpSecrets.ps1
~~~

The script prompts for a hidden Gmail app password and passes JSON to Secret Manager on stdin. Alternatively use Visual Studio Manage User Secrets on HRMS.Api and set Smtp:Username and Smtp:Password. The runtime no longer reads the obsolete ignored config/appsettings.Local.json. User Secrets is a development store outside Git, not a production secret vault. [Microsoft User Secrets documentation](https://learn.microsoft.com/en-us/aspnet/core/security/app-secrets?view=aspnetcore-10.0)

API and worker Development startup now load authentication, the development database connection and Kestrel certificate settings from their shared .NET User Secrets. Existing signing/HMAC/encryption keys were imported without regeneration, and existing SMTP secrets were retained. Visual Studio F5 and ordinary `dotnet run` do not need `Use-LocalAuthentication.ps1`. User Secrets is development-only and is not encrypted by Secret Manager.

The original Windows CurrentUser DPAPI-protected `.local/auth-settings.dpapi` is retained for existing operator/test tooling and recovery. Never delete/replace it to reset an account or change keys casually. Rotation retains old OTP/encryption keys while active challenges need them. On another already-initialized workstation, `scripts/Import-LocalAuthenticationSecrets.ps1` performs a one-time missing-settings-only import into User Secrets; it does not overwrite existing values and never imports SMTP credentials. This import has already been completed on the current machine. The localhost PFX is password protected; the public PEM is used to validate the frontend proxy.

Current local certificate files were exported/trusted during setup. On a fresh machine initialize protected settings, export a password-protected localhost .NET development certificate using dotnet dev-certs, and set the documented HRMS_DEV_CERT_PATH / HRMS_DEV_CERT_CA_PATH / HRMS_DEV_CERT_PASSWORD variables. Never commit keys, PFX files, app passwords or connection credentials.

## Run API worker and frontend

Use the API's `https` launch profile and the worker's `Development` profile. They select Development mode, where the default .NET hosts load the shared User Secrets automatically. SMTP username/password alone are insufficient: Authentication settings, ConnectionStrings:Hrms and Kestrel certificate settings must also exist there. They are already configured on this machine. No startup environment script is required for API/worker.

API terminal:

~~~powershell
dotnet run --project src/HRMS.Api
~~~

For Visual Studio F5 debugging, set HRMS.Api as the startup project and select `https`. Visual Studio can be opened normally. If it was previously launched from a script-configured terminal, save your work and reopen it normally to avoid inherited environment overrides. Environment variables take precedence over User Secrets. Never copy keys into source-controlled appsettings or launchSettings files. `--no-launch-profile` omits the Development environment selection; supply DOTNET_ENVIRONMENT=Development yourself if intentionally using that option.

Worker terminal:

~~~powershell
dotnet run --project src/HRMS.Worker
~~~

Frontend terminal from employee-hrms-web:

~~~powershell
npm run dev
~~~

Open https://localhost:5173/login. The initial administrator login is beejus.pal@gmail.com; the SMTP sender is hamroappinfo@gmail.com. Codes are entered in the app and never copied into logs/chat. The worker must be running to send queued messages.

Vite's local Node configuration reads the existing certificate path/password from this API project's User Secrets and uses the public devcert.pem for proxy trust. This lookup runs only for local HTTPS serving, never in browser code or production builds. Neither API, worker nor frontend needs the environment-loader script for ordinary development startup. Operator/test commands below retain their explicit isolated environment setup.

## Migrations and operator setup

0001_OrganizationFoundation.sql and 0002_PasswordlessAuthentication.sql have been applied to both local databases and are immutable. New changes require a new migration. Neither API nor worker creates databases or applies migrations at startup.

~~~powershell
. .\scripts\Use-LocalAuthentication.ps1
dotnet run --project src/HRMS.DbMigrator -- --plan
dotnet run --project src/HRMS.DbMigrator -- --apply
dotnet run --project src/HRMS.Setup -- --bootstrap
~~~

The plan is an offline embedded-script manifest, not a database pending-script comparison. Explicit apply uses the migration connection and prints only the database name. Bootstrap is idempotent only for the intended existing initial administrator; it refuses elevation of an arbitrary existing account or creation of a second initial administrator. Changed grants revoke affected sessions and increment security versions transactionally.

An authorized local operator can set HRMS_BOOTSTRAP_EMAIL and HRMS_ACCOUNT_ELIGIBLE (True/False), then run HRMS.Setup --set-eligibility. This audits the change, increments the user's security version and revokes sessions/tokens. The operator command is restricted to the named local development instance/database. User provisioning/employee administration UI belongs to Phase 4.

## Authentication contracts

All routes are under /api/v1/auth. Unsafe routes require an allowed HTTPS Origin and X-CSRF-TOKEN paired with the antiforgery cookie.

| Route | Outcome |
| --- | --- |
| GET /csrf | Request token and secure preauthentication/antiforgery cookies. |
| POST /request-otp | Email input; generic 202 challenge, 300-second expiry and 60-second resend cooldown. |
| POST /resend-otp | Bound challenge ID; replacement challenge under the same account/IP budgets. |
| POST /verify-otp | Challenge ID and six-digit OTP; current user/permissions JSON and HttpOnly auth cookies. |
| POST /refresh | Atomic rotation from refresh cookie; strict reuse revokes the family. |
| POST /logout | Current-device revocation/clear, including when access has expired. |
| POST /logout-all | All current user's sessions revoked and security version incremented. |
| GET /me | Current user, live roles/permissions and session metadata, never tokens. |
| GET /sessions | Own active sessions. |
| DELETE /sessions/{id} | Own session revocation; concealed 404 for another owner's ID. |
| POST /activity | Authenticated bounded activity signal; polling/refresh never extends idle time. |

Initial policies: OTP five attempts, three requests per rolling 15 minutes per account, IP request/verify limits, 15-minute access, seven-day absolute session and 24-hour idle lifetime. Settings are validated and configurable. Unknown/inactive addresses get generic challenge responses; no valid code/session is issued to them. SMTP delivery is asynchronous and at least once; failures retry and terminal/expired payloads are scrubbed.

Permission and role policies are registered separately. StrongAuthentication requires a future approved stronger method and cannot be satisfied by email OTP. Sensitive HR/payroll operations must apply that policy when implemented.

Status/liveness/readiness remain separate: GET /api/v1/system/status reports the highest implemented milestone, phase 8 / email-otp; this does not imply Phase 5 or 7 is delivered. /health/live is process-only; /health/ready checks Dapper connectivity; OpenAPI is Development-only.

## Verification

~~~powershell
dotnet restore HRMS.slnx
dotnet build HRMS.slnx --no-restore -m:1 /nodeReuse:false
. .\scripts\Use-LocalAuthentication.ps1 -Database Tests
dotnet test HRMS.slnx --no-build --no-restore -m:1 /nodeReuse:false
dotnet format HRMS.slnx --verify-no-changes --no-restore
~~~

SQL tests use only the explicitly configured dedicated test database, seed isolated synthetic organizations, and never reset/drop either database. DateTime Dapper parameters use datetime2 to preserve the schema's precision at queue/expiry boundaries. Missing SQL configuration is an explicit skip, never proof of migration/concurrency success.

Actual current results and manual checks are in the workspace Phase 6/8 verification report and this repository's attendance/correction guides. Earlier phase reports preserve historical evidence. GitHub workflows have not run because remotes are not supplied. Local testing used the Windows operator identity; distinct least-privilege deployed runtime/migrator identities, production secrets/certificates and multi-instance hosting remain environment work.

No commit, push, merge, deployment or further phase work is authorized by a passing test. Stop at the basic Phase 6/Phase 8 verification boundary.
