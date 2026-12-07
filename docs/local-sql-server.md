# Manual local SQL Server setup

Use the existing SQL Server instance **DESKTOP-TRTIUPB** with Windows Authentication. This guide creates two new isolated databases manually; it does not require Docker, LocalDB, SQL authentication or stored passwords. The application and migrator do not create databases.

For this workspace, both databases were subsequently created with explicit user authorization and their migrations verified during Phase 2. The steps below remain the reproduction guide; skip creation for databases already present and never reset them to repeat verification.

## Create the databases in SSMS

1. Open SQL Server Management Studio and connect to Database Engine, server `DESKTOP-TRTIUPB`, using Windows Authentication.
2. Confirm the connected instance is your local development instance. In Object Explorer, expand **Databases** and check whether either proposed name already exists. Do not delete, overwrite or reuse a database containing unrelated data.
3. Right-click **Databases → New Database**. Enter `SparklingGlamHrms_Development` and create it using your normal local database defaults. Keep database creation permission with the operator, not the application identity.
4. Repeat for `SparklingGlamHrms_Tests`. This dedicated database is the only database the SQL integration tests may use. It must be separate from development and contain no real employee data.
5. Refresh Object Explorer and confirm both names. No application tables are expected until you explicitly run the migrator/tests later.

Alternatively, after checking that the names are unused, manually execute the following in an SSMS query window connected to this exact instance. Each `CREATE DATABASE` runs outside an explicit transaction. This is an alternative to the UI steps, not an additional operation to repeat.

```sql
USE [master];
GO
CREATE DATABASE [SparklingGlamHrms_Development];
GO
CREATE DATABASE [SparklingGlamHrms_Tests];
GO
SELECT [name], [state_desc]
FROM sys.databases
WHERE [name] IN (N'SparklingGlamHrms_Development', N'SparklingGlamHrms_Tests');
GO
```

There is no `DROP DATABASE`, reset or automatic overwrite step. If creation fails because a name exists or access is denied, inspect the target/permissions rather than changing an existing database. [Microsoft documents manual database creation through SSMS and T-SQL](https://learn.microsoft.com/en-us/sql/relational-databases/databases/create-a-database?view=sql-server-ver17).

## Configure process-local connections

Use a PowerShell terminal in `employee-hrms-api`. Keep these environment variables in that terminal only; do not paste credentials into Git or public chat. These examples use Windows integrated authentication and contain no password.

```powershell
$env:ConnectionStrings__Hrms = 'Server=DESKTOP-TRTIUPB;Database=SparklingGlamHrms_Development;Integrated Security=True;Encrypt=True;TrustServerCertificate=True;Connect Timeout=5'
$env:ConnectionStrings__Migrations = 'Server=DESKTOP-TRTIUPB;Database=SparklingGlamHrms_Development;Integrated Security=True;Encrypt=True;TrustServerCertificate=True;Connect Timeout=5'
$env:HRMS_TEST_CONNECTION_STRING = 'Server=DESKTOP-TRTIUPB;Database=SparklingGlamHrms_Tests;Integrated Security=True;Encrypt=True;TrustServerCertificate=True;Connect Timeout=5'
```

`TrustServerCertificate=True` is a deliberate **local development/test only** exception for an installation with a self-signed SQL certificate. Transport remains encrypted, but the certificate is not validated. Prefer a trusted local certificate and `TrustServerCertificate=False` when available. Production/staging require a trusted certificate, server-name validation and separate securely injected credentials; do not copy the local exception into a deployment template. [Microsoft's connection guidance covers integrated authentication and certificate validation](https://learn.microsoft.com/en-us/sql/connect/ado-net/connection-strings?view=sql-server-ver17).

Environment variables override configuration files using `__` for hierarchical keys. The API never uses the migrator connection automatically. Never print these variables during diagnostics. Closing the terminal clears process-local values; use a new terminal to run under a different Windows identity.

## Separate operator migrator and runtime privileges

Database creation belongs to the local operator. The migrator needs the DDL permissions for the reviewed schema and journal inside its existing target database. The API/worker identity needs only CONNECT and the minimum DML/EXECUTE grants required by implemented slices; it must not be sysadmin, db_owner, db_ddladmin or able to create databases. The Phase 2 health check only needs to connect and execute a constant query.

With Windows Authentication, separate connection-string keys do **not** create separate identities. Least privilege requires separate Windows service identities/groups and SQL logins/users, or deliberately running the migrator and API under different approved accounts. A developer's existing sysadmin identity can validate local plumbing but does not prove runtime least privilege. Do not grant production-style broad rights just to make a check pass.

If your Windows account has no SQL access, ask the local SQL administrator to create/map the appropriate Windows login/user for the chosen database. Avoid inventing a domain account or adding server-wide permissions. Later schema permissions should be granted to a dedicated database role on the specific implemented schemas, with audit tables granted INSERT rather than UPDATE/DELETE. [SQL Server supports schema-scoped grants](https://learn.microsoft.com/en-us/sql/t-sql/statements/grant-schema-permissions-transact-sql?view=sql-server-ver17).

## Apply and verify the foundation migration

After both databases exist, verify the SSMS server/database and process-local connection configuration before choosing `--apply`. The migrator prints its database name when applying, but does not pause for interactive confirmation. Its name guard permits only the two foundation database names; it does not prove server identity. The offline plan lists embedded scripts, not the pending scripts in a particular database.

From `employee-hrms-api`, after setting the environment variables above and building:

```powershell
# No SQL connection: inspect the packaged script manifest.
dotnet run --no-build --project src/HRMS.DbMigrator -- --plan

# Explicit schema change against the development migration connection.
dotnet run --no-build --project src/HRMS.DbMigrator -- --apply

# Safe journal rerun: no already-applied script should execute again.
dotnet run --no-build --project src/HRMS.DbMigrator -- --apply

# Uses only HRMS_TEST_CONNECTION_STRING and validates the dedicated test name.
# Applies the real test schema, verifies zero pending scripts and replays DbUp.
dotnet test HRMS.slnx --no-build --filter 'Category=SqlServer'
```

The first development apply creates the organization baseline and journal; the second should have no pending script. No database-creation/reset API is called. In SSMS, select `SparklingGlamHrms_Development` as the query database and verify:

```sql
SELECT DB_NAME() AS CurrentDatabase;
SELECT ScriptName FROM dbo.SchemaVersions ORDER BY ScriptName;
SELECT t.name AS TableName
FROM sys.tables AS t
JOIN sys.schemas AS s ON s.schema_id = t.schema_id
WHERE s.name = N'org';
```

Expect exactly one journal entry ending in `0001_OrganizationFoundation.sql` and the `Organizations` table. The SQL integration test performs equivalent checks on the dedicated test database, including migration replay.

The integration suite applies the real migrations to `SparklingGlamHrms_Tests`, verifies journal replay and exercises actual SQL connectivity/constraints. It does not fall back to the development connection and performs no database deletion/reset. Do not set the test variable to a database used by another project. A missing test variable produces explicitly reported skipped SQL tests, not successful database verification.

Inspect the organization table, constraints and DbUp journal in SSMS after migration. Confirm no employee/user/password tables or seeded admin credentials were introduced during Phase 2. The organization baseline has no real organization row until a later approved setup slice defines it.

## Manual readiness check

Start the API using the backend README, then inspect `/health/live`, `/api/v1/system/status` and `/health/ready`. Liveness/status should work without SQL. Readiness returns unavailable when SQL is missing/unreachable and healthy after the configured database is reachable. A connection check is not proof that all future schema or business features are ready.

If Windows Authentication fails, verify the connecting Windows identity and mapped database user in SSMS. If instance resolution fails, verify `DESKTOP-TRTIUPB` matches your SSMS connection; a named instance would require its suffix. If TLS fails, inspect certificate trust/name instead of disabling encryption globally. Report only sanitized error categories, never a full connection string or credential-bearing exception.
