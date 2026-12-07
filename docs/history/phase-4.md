# Phase 4 API and operator guide

All people routes require HTTPS and a valid live session. Every POST requires an allowed Origin and the identity-matched antiforgery token. Responses are private and not cached. The configured organization comes from server authentication settings, never a client-supplied organization ID.

## Routes

| Route under `/api/v1/people` | Contract and authority |
| --- | --- |
| GET `/lookups/{kind}` | `kind` is departments, designations or locations; returns `{items}`. Requires a people read/create/update permission. |
| POST `/lookups/{kind}` or `/{kind}/{id}` under `/lookups` | Create/update `{code,name,isActive,parentDepartmentId?,address?,version?}`. Update needs base64 rowversion; requires employees.update. Deactivate with isActive=false to retain history. |
| GET `/employees` | Query scope=own/team/all, search, status, departmentId, page and pageSize (1–100). Returns `{items,total,page,pageSize}`. Scope requires employees.read.own, employees.read.team or employees.read respectively. Team means current direct reports. |
| GET `/employees/{id}` | Conceals unauthorized/out-of-organization records with 404. Own/HR readers see phone and emergency contact; team readers do not. No financial fields. |
| POST `/employees` or `/employees/{id}` | Create/update employeeCode, firstName, lastName, workEmail, phone?, joiningDate, leavingDate?, status, emergencyContact? and version on update. Create requires employees.create; update requires employees.update. Creates only the Employee role. |
| GET `/employees/{id}/assignments` | Scoped employment, manager and approver history. |
| POST `/employees/{id}/employment` | departmentId, designationId, workLocationId, employmentType, effectiveFrom, effectiveTo?, version. |
| POST `/employees/{id}/manager` | managerEmployeeId, effectiveFrom, effectiveTo?, version. |
| POST `/employees/{id}/approver` | approverUserId, requestKind (Leave/AttendanceCorrection), effectiveFrom, effectiveTo?, version. Self-approval forbidden; target must be eligible and hold the relevant approval permission. |
| POST `/employees/{id}/{kind}/{assignmentId}/end` | kind=employment/manager/approver, effectiveTo and employee version. Shortens the interval and retains history. All assignment writes require employees.update. |
| GET `/approvers` | requestKind and optional search; eligible permission-filtered candidates, at most 50, requires employees.update. |
| GET `/employees/{id}/photo` | Private image/png bytes; own or HR read permission only. |
| POST `/employees/{id}/photo` or `/photo/remove` | Upload `{contentType:"image/png",imageBase64,version}` or remove `{version}`; employees.update. Returns `{id,version}`. |

Dates are ISO yyyy-MM-dd. Assignment end dates are exclusive; employee leaving date is inclusive. A successor closes an earlier open interval. Overlaps, hierarchy cycles, inactive references and invalid self-assignment are rejected. Saving an employee profile revokes that employee's current sessions and pending codes; assignment/photo changes only advance the profile rowversion. Mailbox changes for accounts with additional authority require an operator process to prevent mailbox takeover of a privileged account. A blocked authentication account remains blocked after ordinary HR edits.

Emergency contact is null or `{name,relationship,phone}` with limits 100/60/40 characters. Photos are limited to 256 KiB and 2048 pixels per dimension. The accepted subset is static non-interlaced 8-bit grayscale/RGB/grayscale-alpha/RGBA PNG. Metadata is stripped and image data recompressed; indexed, animated, interlaced and 16-bit images are rejected. Replaced photo files remain private pending an approved retention process; removal unlinks rather than destroys them.

## Migrations and manager provisioning

0001 and 0002 remain unchanged. Apply 0003_PeopleAndOrganization.sql and 0004_EmployeePhotoFiles.sql through the migrator, using the existing approved databases. No startup DDL or destructive reset is used. The migration grants SuperAdmin/AdminHR explicit employee read/create/update, Employee own read, and Manager own/team read plus attendance-correction/leave approval permissions. It grants no financial permissions and revokes sessions for changed grants. Later approval endpoints must also check resource assignment and prevent self-approval.

The local operator can explicitly add/remove only the fixed Manager role for an existing linked employee. It is not a public web role editor and does not bypass the fail-closed stronger-authentication policy:

```powershell
. .\scripts\Use-LocalAuthentication.ps1
$env:HRMS_EMPLOYEE_EMAIL = 'actual-employee@example.com'
$env:HRMS_MANAGER_ENABLED = 'true' # false removes Manager, retaining Employee
dotnet run --project src/HRMS.Setup -- --set-manager
```

Run from the backend repository. The command is restricted to DESKTOP-TRTIUPB / SparklingGlamHrms_Development. Grants require an active eligible linked employee, reject administrator identities and revoke sessions/tokens/challenges atomically. Repeating the requested state has no extra effect. No real employee was promoted by the implementation verification; tests exercise the shared operation in the isolated test database.

## Verification

Run build, xUnit, formatting and dependency scans as documented in AGENTS.md. Load `Use-LocalAuthentication.ps1 -Database Tests` for SQL tests; never target development for test data. The workspace Phase 4 verification report records actual results and manual checks. No commits or pushes are authorized.
